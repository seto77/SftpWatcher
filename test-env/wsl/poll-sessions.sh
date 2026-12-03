#!/bin/bash
# 開発用 (受入 T15): 試験の間、SSH の接続ごとの sshd のプロセスと、セッションごとのプロセス (internal-sftp など) の親子を控える。
# SFTP だけのサーバー (internal-sftp) では、sshd のログに時刻も pid も出ず、internal-sftp の journal には port が出ないので、
# match-sessions.py internal が、この控えで journal の [pid] を接続 (port) に結ぶ。読むだけで、sshd には触れない。
#   poll-sessions.sh <出力ファイル> [<sshd の待ち受けポート>=2222] [<間隔 秒>=0.2]    (kill で止める)
# 出力の行: 「UNIX 秒 conn <クライアントの port> <pid,pid…>」(ss) と「UNIX 秒 proc <pid> <親> <題名>」(題名が sshd: で始まるプロセス)。
# 変わらない行は繰り返さない (前回と同じ組は書かない)。
set -u
out="$1"; port="${2:-2222}"; gap="${3:-0.2}"
declare -A seen
while :; do
  t=$(date +%s.%N)
  while read -r _ _ _ peer users; do
    p="${peer##*:}"
    pids=$(grep -o 'pid=[0-9]*' <<< "$users" | cut -d= -f2 | sort -n | paste -sd,)
    k="conn $p $pids"
    [ -n "${seen[$k]:-}" ] || { seen[$k]=1; echo "$t $k"; }
  done < <(ss -tnpH state established "( sport = :$port )" 2>/dev/null)
  for pid in $(pgrep -u "$(id -u)" -f '^sshd: '); do
    [ -r "/proc/$pid/stat" ] || continue
    ppid=$(awk '{print $4}' "/proc/$pid/stat" 2>/dev/null) || continue
    title=$(tr '\0' ' ' < "/proc/$pid/cmdline" 2>/dev/null | sed 's/ *$//')
    k="proc $pid $ppid $title"
    [ -n "${seen[$k]:-}" ] || { seen[$k]=1; echo "$t $k"; }
  done
  sleep "$gap"
done >> "$out"
