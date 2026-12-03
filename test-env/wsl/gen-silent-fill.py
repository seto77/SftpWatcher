#!/usr/bin/env python3
"""開発用: 大きさも更新日時も変えずに、中身だけを後から埋める書き手を模擬する。

SFTP から見える属性 (大きさ・更新日時) が最初から最終値のまま、内容だけが後で変わる。
属性の変化では気付けないので、「取得した後の内容の読み直し」が働くかを確かめるのに使う。
(メモリマップで書く書き手や、更新日時を元に戻す書き手を想定した、いちばん意地の悪い場合。)

  gen-silent-fill.py <名前> [--count 4] [--size 8388608] [--stagger 3] [--delay 20]

1. <名前> のフォルダに、最終の大きさで中身がゼロのファイルを --stagger 秒おきに作る。
2. それぞれ、作ってから --delay 秒後に本当の中身を書き込み、更新日時を作ったときの値へ戻す。
3. 生成器の記録 (manifests/<名前>.tsv) には、最終の中身の SHA-256 と、書き終えた時刻を書く。
"""
import argparse
import hashlib
import os
import time


def main():
    p = argparse.ArgumentParser()
    p.add_argument("name")
    p.add_argument("--count", type=int, default=4)
    p.add_argument("--size", type=int, default=8 * 1024 * 1024)
    p.add_argument("--stagger", type=float, default=3.0)
    p.add_argument("--delay", type=float, default=20.0)
    p.add_argument("--prefix", default="fill")
    a = p.parse_args()

    base = os.path.join(os.path.expanduser("~"), "sftpwatcher-test")
    d = os.path.join(base, "data", a.name)
    os.makedirs(d, exist_ok=True)
    os.makedirs(os.path.join(base, "manifests"), exist_ok=True)
    manifest_path = os.path.join(base, "manifests", a.name + ".tsv")

    created = []  # (path, name, 作った時刻 [整数秒], 埋める時刻)
    for i in range(a.count):
        name = f"{a.prefix}_{i + 1:04d}.img"
        path = os.path.join(d, name)
        with open(path, "wb") as f:
            f.truncate(a.size)
        stamp = int(time.time())
        os.utime(path, (stamp, stamp))
        created.append((path, name, stamp, time.time() + a.delay))
        print(f"created {name} size={a.size} mtime={stamp}", flush=True)
        if i + 1 < a.count:
            time.sleep(a.stagger)

    with open(manifest_path, "a") as manifest:
        for path, name, stamp, due in created:
            wait = due - time.time()
            if wait > 0:
                time.sleep(wait)
            block = os.urandom(1 << 20)
            digest = hashlib.sha256()
            with open(path, "r+b") as f:
                written = 0
                while written < a.size:
                    want = min(len(block), a.size - written)
                    f.write(block[:want])
                    digest.update(block[:want])
                    written += want
            # 大きさは変わっていない。更新日時も、作ったときの値に戻す。
            os.utime(path, (stamp, stamp))
            finished = time.time()
            manifest.write(f"{name}\t{a.size}\t{digest.hexdigest()}\t{finished:.3f}\tslow\n")
            manifest.flush()
            print(f"filled  {name} (size and mtime unchanged)", flush=True)


if __name__ == "__main__":
    main()
