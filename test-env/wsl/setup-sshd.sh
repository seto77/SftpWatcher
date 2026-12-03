#!/bin/bash
# 開発用: WSL (Ubuntu) の中に、ユーザー権限だけで動くテスト用 SFTP サーバーを用意する。
# - openssh-server の .deb をホームに展開するだけで、システムにはインストールしない (root 不要)。
# - ポート 2222・127.0.0.1 のみ・鍵認証のみ・SFTP 専用 (シェル不可)。
# - internal-sftp を VERBOSE で動かすので、ログから SFTP 操作の種類を確認できる (受入試験 T15)。
set -euo pipefail

H="$HOME/sftpwatcher-test"
mkdir -p "$H/pkg" "$H/root" "$H/etc" "$H/data" "$H/log"

cd "$H/pkg"
if [ ! -x "$H/root/usr/sbin/sshd" ]; then
  apt-get download openssh-server libwrap0 >/dev/null
  for deb in *.deb; do dpkg -x "$deb" "$H/root"; done
fi

cd "$H"
[ -f etc/ssh_host_ed25519_key ] || ssh-keygen -q -t ed25519 -N "" -f etc/ssh_host_ed25519_key -C sftpwatcher-test-host
[ -f etc/client_key ] || ssh-keygen -q -t ed25519 -N "" -f etc/client_key -C sftpwatcher-test-client
cp etc/client_key.pub etc/authorized_keys
chmod 600 etc/authorized_keys etc/client_key

cat > etc/sshd_config <<EOF
Port 2222
ListenAddress 127.0.0.1
HostKey $H/etc/ssh_host_ed25519_key
PidFile $H/sshd.pid
AuthorizedKeysFile $H/etc/authorized_keys
PasswordAuthentication no
KbdInteractiveAuthentication no
PubkeyAuthentication yes
UsePAM no
StrictModes no
LogLevel VERBOSE
AllowUsers $USER
AllowTcpForwarding no
X11Forwarding no
PermitTTY no
Subsystem sftp internal-sftp -l VERBOSE
ForceCommand internal-sftp -l VERBOSE
MaxSessions 10
MaxStartups 20
EOF

LIBDIR="$(dirname "$(find "$H/root" -name 'libwrap.so.0' | head -1)")"
LD_LIBRARY_PATH="$LIBDIR" "$H/root/usr/sbin/sshd" -t -f "$H/etc/sshd_config"
echo "CONFIG_OK"
echo "host key fingerprint: $(ssh-keygen -lf etc/ssh_host_ed25519_key.pub | awk '{print $2}')"
echo "client key: $H/etc/client_key"
