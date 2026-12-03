#!/bin/bash
# 開発用: テスト用 sshd につながっている SFTP のセッションを、指定の秒数だけ待ってから全部切る (受入試験 T07)。
# サーバー本体 (待ち受けのプロセス) は残るので、クライアントは再接続できる。
#   drop-sessions.sh [待つ秒数=5]
sleep "${1:-5}"
count=$(pgrep -c -f 'sshd: .*@notty' || true)
pkill -f 'sshd: .*@notty' || true
echo "切断したセッション: $count"
