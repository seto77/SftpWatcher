#!/bin/bash
# 開発用: テスト用 sshd をフォアグラウンドで起動する (止めるには Ctrl+C か、このプロセスを終了)。
# ログは ~/sftpwatcher-test/log/sshd.log に追記される。
set -euo pipefail
H="$HOME/sftpwatcher-test"
LIBDIR="$(dirname "$(find "$H/root" -name 'libwrap.so.0' | head -1)")"
export LD_LIBRARY_PATH="$LIBDIR"
exec "$H/root/usr/sbin/sshd" -D -e -f "$H/etc/sshd_config" 2>>"$H/log/sshd.log"
