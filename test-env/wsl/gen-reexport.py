#!/usr/bin/env python3
"""開発用: 利用者がサーバー側で、完成した画像を同じ名前で作り直す (再出力する) 場面を模擬する。

「途中の版をつかんだ後の訂正」とは別の場面である。作り直す前の版 A も、作り直した後の版 B も、完成した版で、
B ができる前に A が手元に見えているのは正当。判定の側は、
- 更新 (B) が手元の完成名に届くまでの時間、
- B を見せた後で、古い A に戻していないこと、
を測る (ベンチマークの live / watch-local。生成器の記録に、同じ名前の行が複数あれば、その名前の版として扱う)。

テスト用サーバーの監視対象ディレクトリへ、
1. 予定の名前を、先に names ファイルへ書き出す (判定の側が、記録に載る前から完成名を見張れるように。--names に渡す)、
2. 版 A を、完成した形で書く (一時名に書いてから改名。記録に 1 行)、
3. --wait 秒だけ待つ、
4. 同じ名前を、別の内容・別の更新日時の版 B に作り直す (記録に、同じ名前でもう 1 行)。

使い方:
  gen-reexport.py <ディレクトリ名> --count 6 --size 29495296 --wait 120 [--in-place]
記録 (manifest) の 1 行: 名前 <TAB> 大きさ <TAB> SHA-256 <TAB> 書き終えた時刻 <TAB> 種類 (normal) <TAB> 版 (1, 2)
"""
import argparse
import hashlib
import os
import time


def write_version(path, size, seed, in_place):
    """1 つの版を書く。in_place でなければ、対象のパターンに合わない一時名に書いてから改名する (途中の状態を、その名前で見せない)。"""
    payload = hashlib.sha256(seed.encode()).digest() * 32768  # 1 MiB の、版ごとに違う塊
    digest = hashlib.sha256()
    target = path if in_place else os.path.join(os.path.dirname(path), "." + os.path.basename(path) + ".writing")
    with open(target, "wb") as f:
        written = 0
        while written < size:
            block = payload[: min(len(payload), size - written)]
            f.write(block)
            digest.update(block)
            written += len(block)
        f.flush()
        os.fsync(f.fileno())
    if not in_place:
        os.replace(target, path)
    return digest.hexdigest(), time.time()


def main():
    p = argparse.ArgumentParser()
    p.add_argument("name")
    p.add_argument("--count", type=int, default=6)
    p.add_argument("--size", type=int, default=29495296)
    p.add_argument("--interval", type=float, default=3.0, help="1 枚ごとの間隔 (秒)")
    p.add_argument("--wait", type=float, default=120.0, help="版 A を書き終えてから、作り直しを始めるまでの秒数")
    p.add_argument("--in-place", action="store_true", help="作り直しを、同じファイルへの上書きで行う (途中の状態が、その名前で見える)")
    p.add_argument("--prefix", default="reexport")
    a = p.parse_args()

    base = os.path.expanduser("~/sftpwatcher-test")
    d = os.path.join(base, "data", a.name)
    os.makedirs(d, exist_ok=True)
    os.makedirs(os.path.join(base, "manifests"), exist_ok=True)
    manifest_path = os.path.join(base, "manifests", a.name + ".tsv")
    names_path = os.path.join(base, "manifests", a.name + ".names")
    names = [f"{a.prefix}_{i + 1:06d}.img" for i in range(a.count)]

    # 予定の名前を先に書き出す。
    with open(names_path, "w") as f:
        f.write("\n".join(names) + "\n")

    with open(manifest_path, "a") as manifest:
        for version in (1, 2):
            for name in names:
                started = time.time()
                digest, finished = write_version(os.path.join(d, name), a.size, f"{name}:{version}", a.in_place and version == 2)
                manifest.write(f"{name}\t{a.size}\t{digest}\t{finished:.3f}\tnormal\t{version}\n")
                manifest.flush()
                remaining = a.interval - (time.time() - started)
                if remaining > 0:
                    time.sleep(remaining)
            if version == 1:
                time.sleep(a.wait)
    print(f"{d}: {len(names)} files, each written twice (re-exported); manifest {manifest_path}; names {names_path}")


if __name__ == "__main__":
    main()
