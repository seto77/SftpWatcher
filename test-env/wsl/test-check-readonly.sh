#!/bin/bash
# 開発用: check-readonly.sh の判定を、作り物のログで確かめる (試験用 sshd には触れない。一時フォルダの中だけ)。
#   bash test-env/wsl/test-check-readonly.sh
set -u
S="$(dirname "$0")/check-readonly.sh"
T=$(mktemp -d)
trap 'rm -rf "$T"' EXIT
D="/home/tester/sftpwatcher-test/data/it's run1"
Q="'/home/tester/sftpwatcher-test/data/it'\\''s run1'"
FIND="printf 'SFTPW-BEGIN-3DB5385B\\0' && env LC_ALL=C find -H $Q -mindepth 1 -maxdepth 1 -printf '%f\\0' && printf 'SFTPW-END-3DB5385B\\0'"
LS="printf 'SFTPW-BEGIN-22912E10\\n' && env LC_ALL=C ls -f $Q && printf 'SFTPW-END-22912E10\\n'"
OPENED="session opened for local user tester from [127.0.0.1]"
CLOSED="session closed for local user tester from [127.0.0.1]"
SFTP_SESSION="Starting session: forced-command (config) 'internal-sftp -l VERBOSE' for tester from 127.0.0.1 port 1 id 0"
COMMAND_SESSION="Starting session: command for tester from 127.0.0.1 port 1 id 1"
AUDIT_SESSION="Starting session: forced-command (config) '/home/tester/sftpwatcher-test/bin/audit-command.sh' for tester from 127.0.0.1 port 1 id"

# 既定の組: SFTP のセッション 1 (操作の記録 1 組) と、コマンドのセッション 2 (記録 2 行)。
printf '%s\n' "$OPENED" "open \"/x/a.img\" flags READ mode 0666" "close \"/x/a.img\" bytes read 100 written 0" "$CLOSED" > "$T/sftp.log"
printf '%s\n' "Starting session: subsystem 'sftp' for tester from 127.0.0.1 port 1 id 0" "$COMMAND_SESSION" "${COMMAND_SESSION/port 1/port 3}" > "$T/sshd.log"
printf '2026-11-26T10:00:00Z\t%s\n' "$FIND" "$LS" > "$T/ok.log"

# run <コマンドの記録> [check-readonly.sh の引数…]。sshd と SFTP のログは SL・JL で差し替えられる。
run() { SSHD_LOG="${SL:-$T/sshd.log}" SFTP_LOG="${JL:-$T/sftp.log}" COMMAND_LOG="$1" bash "$S" "${@:2}" > "$T/out" 2>&1; echo "$?"; }
pass=0; fail=0
expect() { if [ "$1" = "$2" ]; then pass=$((pass+1)); echo "ok   $3"; else fail=$((fail+1)); echo "NG   $3 (終了コード $1、期待 $2)"; tail -4 "$T/out"; fi; }

expect "$(run "$T/ok.log")" 0 "定型の find と ls -f だけ → 合格"
expect "$(run "$T/ok.log" --dir "$D")" 0 "対象のフォルダも一致 → 合格"
expect "$(run "$T/ok.log" --dir "/home/tester/other")" 1 "対象のフォルダが違う → 不合格"
cp "$T/ok.log" "$T/bad.log"; printf '2026-11-26T10:00:01Z\t%s\n' "mkdir /tmp/x" >> "$T/bad.log"
expect "$(run "$T/bad.log")" 1 "定型でないコマンド (mkdir) → 不合格 (件数の不一致より優先)"
printf '2026-11-26T10:00:01Z\t%s\n' "$FIND; touch /tmp/y" "$LS" > "$T/tail.log"
expect "$(run "$T/tail.log")" 1 "定型の後ろに足したコマンド → 不合格"
printf '2026-11-26T10:00:01Z\t%s\n' "${FIND/SFTPW-END-3DB5385B/SFTPW-END-FFFFFFFF}" "$LS" > "$T/nonce.log"
expect "$(run "$T/nonce.log")" 1 "始まりと終わりの印が違う → 不合格"

# ---- 記録の欠け: 合格にしない (判定不能)
expect "$(run "$T/none.log")" 2 "コマンドのセッションがあるのに記録が無い → 判定不能"
: > "$T/empty.log"
expect "$(run "$T/empty.log")" 2 "記録が空 (0 行) → 判定不能"
printf '2026-11-26T10:00:00Z\t%s\n' "$FIND" > "$T/one.log"
expect "$(run "$T/one.log")" 2 "コマンドのセッション 2 件に、記録 1 行 (件数の不一致) → 判定不能"
printf '2026-11-26T10:00:00Z\t%s\n' "$FIND" "$LS" "$FIND" > "$T/three.log"
expect "$(run "$T/three.log")" 2 "コマンドのセッション 2 件に、記録 3 行 (件数の不一致) → 判定不能"
{ printf '2026-11-26T10:00:00Z\t%s\n' "$FIND"; printf '2026-11-26T10:00:01Z\t%s' "${LS:0:30}"; } > "$T/cut.log"
expect "$(run "$T/cut.log")" 2 "最後の行が途中で切れている → 判定不能"
{ printf '%s\n' "2026-11-26T10:00:00Z $FIND"; printf '2026-11-26T10:00:01Z\t%s\n' "$LS"; } > "$T/notab.log"
expect "$(run "$T/notab.log")" 2 "時刻と文の区切りが無い行 → 判定不能"
printf '2026-11-26T10:00:00Z\t%s\n' "$FIND" "" > "$T/blank.log"
expect "$(run "$T/blank.log")" 2 "文の空な行 → 判定不能 (読み飛ばさない)"
grep -v "session " "$T/sftp.log" > "$T/sftp-noopen.log"
expect "$(JL="$T/sftp-noopen.log" run "$T/ok.log")" 2 "SFTP のセッションに、操作の記録の始まりが無い → 判定不能"
grep -v "session closed" "$T/sftp.log" > "$T/sftp-open.log"
expect "$(JL="$T/sftp-open.log" run "$T/ok.log")" 2 "SFTP の操作の記録に終わりが無い (途中で切れた・まだ接続中) → 判定不能"
expect "$(run "$T/ok.log" --since "2026-11-26 10:00:00")" 2 "--since だけで、sshd のログの範囲 (--from-line) が無い → 判定不能"

# ---- 範囲: 試験の前の行は数えない
{ printf '%s\n' "Starting session: command for tester from 127.0.0.1 port 9 id 1" "Starting session: shell on pts/0 for tester from 127.0.0.1 port 9 id 0"; cat "$T/sshd.log"; } > "$T/sshd-old.log"
expect "$(SL="$T/sshd-old.log" run "$T/ok.log" --since "2026-11-26 10:00:00" --from-line 2)" 0 "--from-line より前の行 (前の試験) は数えない → 合格"
{ printf '2026-11-26T09:00:00Z\t%s\n' "ls -la /"; cat "$T/ok.log"; } > "$T/ok-old.log"
expect "$(run "$T/ok-old.log" --commands-from-line 1)" 0 "--commands-from-line より前の記録は数えない → 合格"
expect "$(run "$T/ok-old.log")" 1 "範囲を指定しなければ、前の記録も見る (定型でない) → 不合格"

# ---- ForceCommand audit-command.sh: sshd は、どのセッションも forced-command (config) '…/audit-command.sh' と書く
printf '%s\n' "$AUDIT_SESSION 0" "$AUDIT_SESSION 1" "$AUDIT_SESSION 2" > "$T/sshd-audit.log"
printf '2026-11-26T10:00:00Z\t%s\n' "(SFTP) internal-sftp -l VERBOSE" "$FIND" "$LS" > "$T/audit.log"
expect "$(SL="$T/sshd-audit.log" run "$T/audit.log" --dir "$D")" 0 "audit-command.sh を通る SFTP 1・定型 2 → 合格"
printf '2026-11-26T10:00:00Z\tpid=101 ppid=100 port=1\t%s\n' "(SFTP) /x/sftp-server -l VERBOSE" "$FIND" "$LS" > "$T/audit-ids.log"
expect "$(SL="$T/sshd-audit.log" run "$T/audit-ids.log" --dir "$D")" 0 "番号つきの記録 (pid・ppid・port) の SFTP 1・定型 2 → 合格"
printf '2026-11-26T10:00:00Z\tpid=101 ppid=100 port=1\t%s\n' "(SFTP) /x/sftp-server -l VERBOSE" "$FIND" "rm -rf /x" > "$T/audit-ids-bad.log"
expect "$(SL="$T/sshd-audit.log" run "$T/audit-ids-bad.log")" 1 "番号つきの記録に定型でないコマンド → 不合格"
printf '2026-11-26T10:00:00Z\t%s\n' "(SFTP) internal-sftp -l VERBOSE" "(SFTP) internal-sftp -l VERBOSE" "$FIND" > "$T/audit-2sftp.log"
expect "$(SL="$T/sshd-audit.log" run "$T/audit-2sftp.log")" 2 "SFTP の記録 2 行に、操作の記録 1 組 → 判定不能"
printf '2026-11-26T10:00:00Z\t%s\n' "(SFTP) internal-sftp -l VERBOSE" "(シェルの要求: 拒否)" "$FIND" > "$T/audit-shell.log"
expect "$(SL="$T/sshd-audit.log" run "$T/audit-shell.log")" 1 "シェルの要求 (拒否した) → 不合格"

# ---- SFTP の操作・セッションの種類
printf '%s\n' "open \"/x/b.img\" flags WRITE,CREATE mode 0666" >> "$T/sftp.log"
expect "$(run "$T/ok.log")" 1 "SFTP の書き込み → 不合格"
READ_PAIR=("open \"/x/a.img\" flags READ mode 0666" "close \"/x/a.img\" bytes read 100 written 0")
printf '%s\n' "$OPENED" "${READ_PAIR[@]}" "$CLOSED" > "$T/sftp.log"
printf '%s\n' "$SFTP_SESSION" > "$T/sshd.log"
expect "$(run "$T/none.log")" 0 "SFTP だけのサーバー (コマンドは動かない) → 合格"
printf '%s\n' "$OPENED" "$OPENED" "${READ_PAIR[@]}" "$CLOSED" "$CLOSED" > "$T/sftp2.log"
printf '%s\n' "$SFTP_SESSION" "${SFTP_SESSION/id 0/id 1}" > "$T/sshd2.log"
expect "$(SL="$T/sshd2.log" JL="$T/sftp2.log" run "$T/none.log")" 0 "SFTP だけのサーバーで、SFTP のセッション 2 件に記録 2 組 → 合格"
expect "$(SL="$T/sshd2.log" run "$T/none.log")" 2 "SFTP のセッション 2 件に、操作の記録 1 組 (断った要求の数を渡さない) → 判定不能"
# SFTP だけのサーバーは、コマンドの要求を internal-sftp を起動せずに断る (journal に何も出ない)。アプリのログの試みの数を --refused で渡す。
expect "$(SL="$T/sshd2.log" run "$T/none.log" --refused 1)" 0 "SFTP のセッション 2 件 = 記録 1 組 + 断った要求 1 (--refused 1) → 合格"
expect "$(SL="$T/sshd2.log" run "$T/none.log" --refused 2)" 2 "--refused が多すぎる (記録 1 組 + 2 ≠ 2) → 判定不能"
printf '%s\n' "$OPENED" "${READ_PAIR[0]}" "$CLOSED" > "$T/sftp-lost.log"
expect "$(JL="$T/sftp-lost.log" run "$T/none.log")" 2 "open に対になる close が無い (ログの欠けの疑い) → 判定不能"
printf '%s\n' "$OPENED" "open \"/x/m.tsv\" flags READ mode 0666" "sent status No such file" "open \"/x/m.tsv\" flags READ mode 0666" "sent status No such file" \
  "${READ_PAIR[@]}" "opendir \"/x/no\"" "sent status No such file" "$CLOSED" > "$T/sftp-failed.log"
expect "$(JL="$T/sftp-failed.log" run "$T/none.log")" 0 "失敗した open・opendir (すぐ後が sent status) は対に数えない → 合格"
printf '%s\n' "Starting session: shell on pts/0 for tester from 127.0.0.1 port 1 id 0" >> "$T/sshd.log"
expect "$(run "$T/none.log")" 1 "シェルのセッション → 不合格"

# ---- 禁止の操作が多数ある (説明に先頭 5 行だけを出すときに、判定を取りこぼさない。r4-out.md 4 章の SIGPIPE の見落とし)
printf '%s\n' "$SFTP_SESSION" > "$T/sshd-many.log"
many() { # many <行の雛形 (%d に番号)> <件数> > ファイル: 読み取り 1 件の正しい組の中に、禁止の行を多数入れる
  echo "$OPENED"; printf '%s\n' "${READ_PAIR[@]}"
  awk -v t="$1" -v n="$2" 'BEGIN { for (i = 1; i <= n; i++) { s = t; sub(/%d/, i, s); print s } }'
  echo "$CLOSED"
}
many 'remove name "/x/run_%d.img"' 20000 > "$T/many-remove.log"
expect "$(SL="$T/sshd-many.log" JL="$T/many-remove.log" run "$T/none.log")" 1 "削除が 2 万行 → 不合格"
many 'open "/x/w_%d.img" flags WRITE,CREATE,TRUNCATE mode 0644' 20000 > "$T/many-write.log"
expect "$(SL="$T/sshd-many.log" JL="$T/many-write.log" run "$T/none.log")" 1 "書き込み用の open が 2 万行 → 不合格"
many 'close "/x/w_%d.img" bytes read 0 written 4096' 20000 > "$T/many-written.log"
expect "$(SL="$T/sshd-many.log" JL="$T/many-written.log" run "$T/none.log")" 1 "書き込んだバイト数のある close が 2 万行 → 不合格"
{ cat "$T/sshd-many.log"; seq 1 20000 | sed 's/.*/Starting session: shell on pts\/0 for tester from 127.0.0.1 port & id 0/'; } > "$T/sshd-many-shell.log"
expect "$(SL="$T/sshd-many-shell.log" JL="$T/sftp.log" run "$T/none.log")" 1 "シェルのセッションが 2 万件 → 不合格"
grep -q "(20000 行。先頭 5 行)" "$T/out" && pass=$((pass+1)) && echo "ok   件数 (2 万行) と先頭 5 行を説明に出す" \
  || { fail=$((fail+1)); echo "NG   件数と先頭 5 行の説明が無い"; tail -8 "$T/out"; }
echo "合格 $pass / 不合格 $fail"
[ "$fail" = 0 ]
