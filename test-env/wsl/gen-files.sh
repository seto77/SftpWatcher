#!/bin/bash
# 開発用: 列挙性能の試験に使う小さなダミーファイルを大量に作る。
#   gen-files.sh <ディレクトリ名> <件数> [1ファイルのバイト数=1024]
# 例: gen-files.sh n50000 50000
# 番号には欠番を入れ (7 の倍数を飛ばす)、対象外の拡張子・サブディレクトリも少し混ぜる。
set -euo pipefail
NAME="$1"; COUNT="$2"; SIZE="${3:-1024}"
D="$HOME/sftpwatcher-test/data/$NAME"
mkdir -p "$D"
python3 - "$D" "$COUNT" "$SIZE" <<'PY'
import os, sys
d, count, size = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
made, i = 0, 0
while made < count:
    i += 1
    if i % 7 == 0:
        continue  # 欠番
    p = os.path.join(d, f"run_{i:07d}.img")
    if not os.path.exists(p):
        # 中身は番号から決まる擬似データ (後でハッシュ照合できるように決定的にする)
        seed = (f"{i:07d}".encode() * (size // 7 + 1))[:size]
        with open(p, "wb") as f:
            f.write(seed)
    made += 1
# 対象外のエントリ
for n in ("notes.txt", "summary.log"):
    with open(os.path.join(d, n), "w") as f:
        f.write("not a target\n")
os.makedirs(os.path.join(d, "subdir.img"), exist_ok=True)
print(f"{d}: {made} files of {size} bytes")
PY
