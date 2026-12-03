#!/bin/bash
# 開発用: 既存のテストデータの各ファイルを指すシンボリックリンクだけのディレクトリを作る。
# 「監視するフォルダの中身がリンクだった場合」に、クライアントの一覧取得がどうなるかを調べるため。
#   gen-links.sh <元のディレクトリ名> <作るディレクトリ名>
# 例: gen-links.sh n10000 links10000
set -euo pipefail
SRC="$HOME/sftpwatcher-test/data/$1"
DST="$HOME/sftpwatcher-test/data/$2"
mkdir -p "$DST"
python3 - "$SRC" "$DST" <<'PY'
import os, sys
src, dst = sys.argv[1], sys.argv[2]
made = 0
for name in os.listdir(src):
    if name.endswith(".img") and os.path.isfile(os.path.join(src, name)):
        link = os.path.join(dst, name)
        if not os.path.lexists(link):
            os.symlink(os.path.join(src, name), link)
        made += 1
print(f"{dst}: {made} symlinks")
PY
