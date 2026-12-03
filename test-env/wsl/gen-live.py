#!/usr/bin/env python3
"""開発用: 実験中の画像の生成を模擬する (SPEC 9.2)。

テスト用サーバーの監視対象ディレクトリへ、一定の間隔でファイルを書いていく。
- 番号には欠番を入れ、ときどき番号の順と違う順に書く。
- 1 ファイルを何回かに分けて書く (書き込み途中の状態を作る)。
- 指定した割合で「途中で長く止まる」書き方を混ぜる (完成判定の限界を調べるため)。
- 書き終えた時刻とハッシュを、監視対象の外にある一覧 (manifest) に記録する。

使い方:
  gen-live.py <ディレクトリ名> --count 40 --interval 3 --size 29495296
"""
import argparse
import hashlib
import os
import random
import time


def main():
    p = argparse.ArgumentParser()
    p.add_argument("name")
    p.add_argument("--count", type=int, default=40)
    p.add_argument("--interval", type=float, default=3.0, help="書き始めから次の書き始めまでの秒数")
    p.add_argument("--size", type=int, default=29495296)
    p.add_argument("--chunks", type=int, default=8, help="1 ファイルを何回に分けて書くか")
    p.add_argument("--chunk-delay", type=float, default=0.05, help="分割書き込みの間の秒数")
    p.add_argument("--pause-every", type=int, default=0, help="この件数ごとに、途中で長く止まる書き方をする (0 = しない)")
    p.add_argument("--pause", type=float, default=1.0, help="途中で止まる秒数")
    p.add_argument("--preallocate", action="store_true", help="最終サイズを先に確保してから書く")
    p.add_argument("--prefix", default="live")
    p.add_argument("--seed", type=int, default=1)
    a = p.parse_args()

    base = os.path.expanduser("~/sftpwatcher-test")
    d = os.path.join(base, "data", a.name)
    os.makedirs(d, exist_ok=True)
    os.makedirs(os.path.join(base, "manifests"), exist_ok=True)
    manifest_path = os.path.join(base, "manifests", a.name + ".tsv")

    rng = random.Random(a.seed)

    # 欠番あり・ところどころ順不同の番号列を作る。
    numbers, n = [], 0
    while len(numbers) < a.count:
        n += 1
        if n % 7 == 0:
            continue
        numbers.append(n)
    for i in range(0, len(numbers) - 3, 5):
        numbers[i], numbers[i + 2] = numbers[i + 2], numbers[i]

    payload = os.urandom(1 << 20)
    with open(manifest_path, "a") as manifest:
        for index, number in enumerate(numbers):
            started = time.time()
            name = f"{a.prefix}_{number:06d}.img"
            path = os.path.join(d, name)
            digest = hashlib.sha256()
            slow = a.pause_every > 0 and (index + 1) % a.pause_every == 0
            chunk = max(1, a.size // a.chunks)
            with open(path, "wb") as f:
                if a.preallocate:
                    f.truncate(a.size)
                written = 0
                part = 0
                while written < a.size:
                    want = min(chunk, a.size - written)
                    # 中身はファイルごとに変える (乱数の塊を番号でずらして使う)。
                    offset = (number * 7919 + written) % (len(payload) - 1)
                    block = (payload[offset:] + payload[:offset]) * (want // len(payload) + 1)
                    block = block[:want]
                    f.write(block)
                    f.flush()
                    digest.update(block)
                    written += want
                    part += 1
                    if written < a.size:
                        time.sleep(a.pause if slow and part == a.chunks // 2 else a.chunk_delay)
            finished = time.time()
            manifest.write(f"{name}\t{a.size}\t{digest.hexdigest()}\t{finished:.3f}\t{'slow' if slow else 'normal'}\n")
            manifest.flush()
            remaining = a.interval - (time.time() - started) + rng.uniform(-0.2, 0.2)
            if remaining > 0 and index + 1 < len(numbers):
                time.sleep(remaining)
    print(f"{d}: {len(numbers)} files written, manifest {manifest_path}")


if __name__ == "__main__":
    main()
