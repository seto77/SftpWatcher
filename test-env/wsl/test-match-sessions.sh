#!/bin/bash
# 開発用: match-sessions.py の判定を、作り物のログで確かめる (一時フォルダの中だけ。sshd には触れない)。
#   bash test-env/wsl/test-match-sessions.sh
# ログの形は、OpenSSH 9.6 の sshd (-E、LogLevel DEBUG1 / VERBOSE)・audit-command.sh・journalctl -o json の実物に合わせてある。
set -u
D0="$(dirname "$0")"
M="$D0/match-sessions.py"
C="$D0/check-readonly.sh"
T=$(mktemp -d)
trap 'rm -rf "$T"' EXIT
DIR="/home/tester/sftpwatcher-test/data/demo"
FIND="printf 'SFTPW-BEGIN-01E6D457\\0' && env LC_ALL=C find -H '$DIR' -mindepth 1 -maxdepth 1 -printf '%f\\0' && printf 'SFTPW-END-01E6D457\\0'"
LS="printf 'SFTPW-BEGIN-97252EDA\\n' && env LC_ALL=C ls -f '$DIR' && printf 'SFTPW-END-97252EDA\\n'"
AUD="forced-command (config) '/home/tester/sftpwatcher-test/acc-t15/bin/audit-command.sh'"
SRV="/home/tester/sftpwatcher-test/acc-t15/root/usr/lib/openssh/sftp-server -l VERBOSE"

# sshd の 1 接続 (port, 子 ppid): sess <port> <ppid> <id:pid:req> ...
sess() {
  local port=$1 ppid=$2; shift 2
  echo "Connection from 127.0.0.1 port $port on 127.0.0.1 port 2350 rdomain \"\""
  echo "Accepted publickey for tester from 127.0.0.1 port $port ssh2: ED25519 SHA256:x"
  echo "User child is on pid $ppid"
  local s
  for s in "$@"; do
    IFS=: read -r id pid req <<< "$s"
    echo "debug1: session_input_channel_req: session $id req $req"
    echo "Starting session: $AUD for tester from 127.0.0.1 port $port id $id"
    echo "debug1: session_exit_message: session $id channel $id pid $pid exit 0"
    echo "Close session: user tester from 127.0.0.1 port $port id $id"
  done
}
rec() { printf '2026-11-27T00:00:00Z\tpid=%s ppid=%s port=%s\t%s\n' "$1" "$2" "$3" "$4"; }
# journal の 1 行 (json): j <ident> <pid> <文>
j() { python3 -c 'import json,sys; print(json.dumps({"SYSLOG_IDENTIFIER": sys.argv[1], "_PID": sys.argv[2], "MESSAGE": sys.argv[3], "__REALTIME_TIMESTAMP": "1795737000000000"}))' "$@"; }
sftp_ops() { # sftp_ops <ident> <pid> [追加の行…]
  local id=$1 pid=$2; shift 2
  j "$id" "$pid" "session opened for local user tester from [127.0.0.1]"
  j "$id" "$pid" "opendir \"$DIR\""; j "$id" "$pid" "closedir \"$DIR\""
  j "$id" "$pid" "open \"$DIR/a.img\" flags READ mode 0666"; j "$id" "$pid" "close \"$DIR/a.img\" bytes read 100 written 0"
  local x; for x in "$@"; do j "$id" "$pid" "$x"; done
  j "$id" "$pid" "session closed for local user tester from [127.0.0.1]"
}
pass=0; fail=0
expect() { if [ "$1" = "$2" ]; then pass=$((pass+1)); echo "ok   $3"; else fail=$((fail+1)); echo "NG   $3 (終了コード $1、期待 $2)"; tail -5 "$T/out"; fi; }
audit() { python3 "$M" audit --sshd-log "$T/sshd.log" --commands "$1" --journal "$2" "${@:3}" > "$T/out" 2>&1; echo "$?"; }

# ---- audit: 接続 2 本 (各 SFTP 1・名前だけの一覧 1)
{ sess 5001 100 0:101:subsystem 1:102:exec; sess 5002 200 0:201:subsystem 1:202:exec; } > "$T/sshd.log"
{ rec 101 100 5001 "(SFTP) $SRV"; rec 102 100 5001 "$FIND"; rec 201 200 5002 "(SFTP) $SRV"; rec 202 200 5002 "$LS"; } > "$T/rec.log"
{ sftp_ops sftp-server 101; sftp_ops sftp-server 201; } > "$T/j.json"
expect "$(audit "$T/rec.log" "$T/j.json" --dir "$DIR")" 0 "audit: 2 接続 × (SFTP 1・定型 1) → 合格"
expect "$(audit "$T/rec.log" "$T/j.json" --dir /home/tester/other)" 1 "audit: 対象のフォルダが違う → 不合格"

# 査読の指摘: 接続 5002 の記録が欠け、接続 5001 の記録が重複した。件数 (4 行 = 4 件) は合う。
{ rec 101 100 5001 "(SFTP) $SRV"; rec 102 100 5001 "$FIND"; rec 102 100 5001 "$FIND"; rec 201 200 5002 "(SFTP) $SRV"; } > "$T/rec-dup.log"
expect "$(audit "$T/rec-dup.log" "$T/j.json")" 2 "audit: 1 本の記録の欠けを、別の 1 本の重複が埋めた → 判定不能"
SSHD_LOG="$T/sshd.log" SFTP_LOG=<(python3 -c 'import json,sys
for l in open(sys.argv[1]): print(json.loads(l)["MESSAGE"])' "$T/j.json") COMMAND_LOG="$T/rec-dup.log" bash "$C" > "$T/out" 2>&1
expect "$?" 0 "(同じ記録を check-readonly.sh に渡すと、件数が合うので合格になる = 件数の照合の限界)"

{ rec 101 100 5001 "(SFTP) $SRV"; rec 102 100 5001 "$FIND"; rec 201 200 5002 "(SFTP) $SRV"; } > "$T/rec-miss.log"
expect "$(audit "$T/rec-miss.log" "$T/j.json")" 2 "audit: 子プロセス 202 の記録が無い → 判定不能"
{ rec 101 100 5001 "(SFTP) $SRV"; rec 102 100 5001 "$FIND"; rec 201 200 5002 "(SFTP) $SRV"; rec 202 200 5002 "rm -rf $DIR"; } > "$T/rec-bad.log"
expect "$(audit "$T/rec-bad.log" "$T/j.json")" 1 "audit: 定型でないコマンド → 不合格"
{ rec 101 100 5001 "(SFTP) $SRV"; rec 102 100 5001 "$FIND"; rec 201 200 5002 "(SFTP) $SRV"; rec 202 200 5002 "(シェルの要求: 拒否)"; } > "$T/rec-shell.log"
expect "$(audit "$T/rec-shell.log" "$T/j.json")" 1 "audit: シェルの要求 → 不合格"
printf '2026-11-27T00:00:00Z\t%s\n' "(SFTP) $SRV" "$FIND" "(SFTP) $SRV" "$LS" > "$T/rec-noid.log"
expect "$(audit "$T/rec-noid.log" "$T/j.json")" 2 "audit: 番号の無い記録 (古い形) → 判定不能 (1 つずつ結べない)"
{ sftp_ops sftp-server 101 'remove name "/x/a.img"'; sftp_ops sftp-server 201; } > "$T/j-rm.json"
expect "$(audit "$T/rec.log" "$T/j-rm.json")" 1 "audit: SFTP の削除 → 不合格"
{ sftp_ops sftp-server 101; sftp_ops sftp-server 201; sftp_ops sftp-server 301; } > "$T/j-extra.json"
expect "$(audit "$T/rec.log" "$T/j-extra.json")" 2 "audit: 記録の無い sftp-server のプロセス → 判定不能"
{ sftp_ops sftp-server 101; sftp_ops sftp-server 201 | grep -v 'session closed'; } > "$T/j-cut.json"
expect "$(audit "$T/rec.log" "$T/j-cut.json")" 2 "audit: session closed の無い SFTP のセッション → 判定不能"
{ sftp_ops sftp-server 101; sftp_ops sftp-server 201 | grep -v 'close \\"'; } > "$T/j-lost.json"
expect "$(audit "$T/rec.log" "$T/j-lost.json")" 2 "audit: open と close が対にならない (ログの欠け) → 判定不能"
{ sftp_ops sftp-server 101 "open \"$DIR/m.tsv\" flags READ mode 0666" "sent status No such file" "opendir \"$DIR/no\"" "sent status No such file"; sftp_ops sftp-server 201; } > "$T/j-failed.json"
expect "$(audit "$T/rec.log" "$T/j-failed.json")" 0 "audit: 失敗した open・opendir (すぐ後が sent status) は対に数えない → 合格"
{ sftp_ops sftp-server 101; sftp_ops sftp-server 201; sftp_ops sftp-server 102; } > "$T/j-cmd.json"
expect "$(audit "$T/rec.log" "$T/j-cmd.json")" 2 "audit: コマンドのセッションの pid に SFTP の操作がある → 判定不能"
{ sess 5001 100 0:101:subsystem 1:102:shell; sess 5002 200 0:201:subsystem 1:202:exec; } > "$T/sshd.log"
expect "$(audit "$T/rec.log" "$T/j.json")" 1 "audit: シェルの要求 (sshd の DEBUG1) → 不合格"
{ sess 5001 100 0:101:subsystem 1:102:exec; sess 5002 200 0:201:subsystem 1:202:exec; } | grep -v 'pid 202 exit' > "$T/sshd.log"
expect "$(audit "$T/rec.log" "$T/j.json")" 2 "audit: sshd のログに子プロセス 202 の終わりが無い → 判定不能"
{ sess 5001 100 0:101:subsystem 1:102:exec; sess 5002 200 0:201:subsystem 1:202:exec;
  echo "Starting session: shell on pts/0 for tester from 127.0.0.1 port 5003 id 0"; } > "$T/sshd.log"
expect "$(audit "$T/rec.log" "$T/j.json")" 1 "audit: audit-command.sh を通らないシェルのセッション → 不合格"

# ---- internal: SFTP だけのサーバー。控え (ss・/proc) で journal の [pid] を接続に結ぶ
isess() { # isess <port> <id…>
  local port=$1; shift; local id
  for id in "$@"; do
    echo "Starting session: forced-command (config) 'internal-sftp -l VERBOSE' for tester from 127.0.0.1 port $port id $id"
    echo "Close session: user tester from 127.0.0.1 port $port id $id"
  done
}
internal() { python3 "$M" internal --sshd-log "$T/isshd.log" --ss "$1" --journal "$2" "${@:3}" > "$T/out" 2>&1; echo "$?"; }
# 接続 6001: SFTP (id 0、internal-sftp[303]) と、名前だけの一覧のコマンドの要求 (id 1)。コマンドの要求は sshd が internal-sftp を
# 起動せずに断るので、journal にもプロセスの控えにも出ない (実物の 2222 で確認した形)。接続 6002: ほかの試験 (別のフォルダだけを読む)。
{ isess 6001 0 1; isess 6002 0; } > "$T/isshd.log"
{ echo "1.0 conn 6001 300,302"; echo "1.0 proc 302 300 sshd: tester@notty"; echo "1.0 proc 303 302 sshd: tester@internal-sftp"
  echo "1.0 conn 6002 400,402"; echo "1.0 proc 402 400 sshd: tester@notty"; echo "1.0 proc 403 402 sshd: tester@internal-sftp"; } > "$T/ss.txt"
{ sftp_ops internal-sftp 303; sftp_ops internal-sftp 403 | sed "s|$DIR|/home/tester/sftpwatcher-test/data/other|"; } > "$T/ij.json"
expect "$(internal "$T/ss.txt" "$T/ij.json" --expect-refused 1)" 0 "internal: 2 接続 (SFTP 2・断った要求 1、アプリの試み 1) → 合格"
expect "$(internal "$T/ss.txt" "$T/ij.json" --only-dir "$DIR" --expect-refused 1)" 0 "internal: --only-dir で自分の接続だけ → 合格"
expect "$(internal "$T/ss.txt" "$T/ij.json")" 2 "internal: 断った要求 1 件に、アプリの試み 0 (--expect-refused 無し) → 判定不能"
grep -v "proc 403" "$T/ss.txt" > "$T/ss-miss.txt"
expect "$(internal "$T/ss-miss.txt" "$T/ij.json" --expect-refused 1)" 2 "internal: 控えに無い internal-sftp のプロセス → 判定不能"
expect "$(internal "$T/ss-miss.txt" "$T/ij.json" --only-dir "$DIR" --expect-refused 1)" 0 "internal: --only-dir なら、ほかの試験の結べないプロセスは対象外 → 合格"
{ isess 6001 0 1 2; isess 6002 0; } > "$T/isshd.log"
expect "$(internal "$T/ss.txt" "$T/ij.json" --expect-refused 1)" 2 "internal: 自分の接続のセッションが 1 件多い (断った要求 2 ≠ 試み 1) → 判定不能"
{ isess 6001 0 1; isess 6002 0; } | grep -v "port 6001 id 1" > "$T/isshd.log"; echo "Starting session: forced-command (config) 'internal-sftp -l VERBOSE' for tester from 127.0.0.1 port 6001 id 1" >> "$T/isshd.log"
expect "$(internal "$T/ss.txt" "$T/ij.json" --expect-refused 1)" 2 "internal: Close session の無いセッション (まだ接続中) → 判定不能"
{ isess 6001 0 1; isess 6002 0; } > "$T/isshd.log"
{ sftp_ops internal-sftp 303 "mkdir name \"$DIR/x\" mode 0777"; sftp_ops internal-sftp 403; } > "$T/ij-mk.json"
expect "$(internal "$T/ss.txt" "$T/ij-mk.json" --expect-refused 1)" 1 "internal: フォルダの作成 → 不合格"
echo "合格 $pass / 不合格 $fail"
[ "$fail" = 0 ]
