#!/bin/bash
# 開発用: テストデータのディレクトリにある *.img の SHA-256 を「ハッシュ  名前」の形で出す (ローカルと照合するため)。
#   sha256-dir.sh <ディレクトリ名>
cd "$HOME/sftpwatcher-test/data/$1" && sha256sum -- *.img
