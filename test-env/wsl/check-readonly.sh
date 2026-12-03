#!/bin/bash
# 開発用: テスト用 sshd のログから、行われた操作を数え、「サーバーを書き換えていない」ことを判定する (受入試験 T15)。
#
# 合格の条件 (作者の判断 2026-11-26: 読み取り専用の定型のコマンドだけを試し、フォルダの作成・ファイルの移動など、サーバー側を変える操作はしない。
# SPEC.md 2 章・T15 の「シェルは使わない」に対する例外。docs/DEVELOPMENT.md 2 章の T15 を参照):
#   - SFTP の書き込み系の操作 (書き込み用の open、remove、rename、mkdir、rmdir、属性変更、リンク作成、書き込み) が 0 件。
#   - SFTP 以外のセッションは、アプリの「名前だけの一覧」(1.17) の定型のコマンドだけ:
#       printf 'SFTPW-BEGIN-<印>\0' && env LC_ALL=C find -H '<フォルダ>' -mindepth 1 -maxdepth 1 -printf '%f\0' && printf 'SFTPW-END-<印>\0'
#       printf 'SFTPW-BEGIN-<印>\n' && env LC_ALL=C ls -f '<フォルダ>' && printf 'SFTPW-END-<印>\n'
#     (src/SftpWatcher.Core/Sftp/NameListing.cs の NameListingScript.Build と同じ形)。それ以外のコマンド・シェル・端末は 0 件。
#   - --dir を指定したら、コマンドの対象のフォルダは、そのフォルダだけ。
#   - **同じ試験時間帯の SSH のセッションを 1 つずつ、記録に対応付けられること** (記録の欠けを合格にしない。r3-out.md 受入の A):
#       SFTP のセッション (subsystem 'sftp'・forced-command 'internal-sftp …') → SFTP の操作の記録の「session opened … / session closed …」1 組。
#       audit-command.sh を通るセッション (forced-command (config) '…/audit-command.sh') と、コマンドのセッション (command)
#         → コマンドの記録 1 行 (SFTP なら「(SFTP) …」の行と、SFTP の操作の記録の 1 組。コマンドなら定型の文)。
#     対応の無いセッション、空の記録、形の崩れた記録、終わりの無い (途中で切れた・まだ接続中の) SFTP の記録、journald が捨てたログがあれば「判定不能」。
#
# ⚠ この台本の「対応付け」は、種類ごとの**件数の照合**です (sshd のログの「Starting session」の件数 = 記録の行数、
#   SFTP のセッションの件数 = journal の session opened の件数 = session closed の件数)。あるセッションの記録の欠けを、別のセッションの
#   重複が埋めた場合は区別できません (r4-out.md 4 章)。セッションを 1 つずつ対応付けるには、次のどちらかを使います:
#   - コマンドを許すサーバー (ForceCommand に audit-command.sh): sshd を LogLevel DEBUG1 で動かし、match-sessions.py で、
#     接続 (port)・セッション (id)・子プロセス (pid) を sshd のログ・記録・journal の間で 1 つずつ結ぶ。
#   - SFTP だけのサーバー (internal-sftp): 試験の間、接続ごとの sshd のプロセス番号を ss で控え (match-sessions.py の --ss)、
#     journal の internal-sftp[pid] を接続 (port) に結ぶ。
#   どちらも、ほかの人が同じサーバーを使っていない、専用の短い試験時間帯で行う。
#
# 使い方:
#   n=$(wc -l < ~/sftpwatcher-test/log/sshd.log); m=$(wc -l < ~/sftpwatcher-test/log/commands.log 2>/dev/null || echo 0); t=$(date '+%F %T')
#   (試験: アプリで監視して、止める。セッションが全部閉じてから)
#   check-readonly.sh --since "$t" --from-line "$n" --commands-from-line "$m" [--dir 監視したフォルダ] [--commands コマンドの記録] [--refused N]
#   (先頭の引数が -- で始まらなければ、従来どおり「いつ以降」として扱う)
#
# - セッションの種類は sshd 自身のログ (既定 ~/sftpwatcher-test/log/sshd.log。時刻が入らないので、範囲は --from-line の行数で区切る) に出る。
#   --since (journal の範囲) と --from-line (sshd のログの範囲) は、両方指定するか、両方とも指定しない (片方だけでは範囲が揃わないので判定不能)。
# - sshd は実行したコマンドの文をログに書かないので、コマンドを許すサーバーで確かめるときは、ForceCommand に audit-command.sh を指定して、
#   コマンドの記録 (既定 ~/sftpwatcher-test/log/commands.log) を取る (SFTP のセッションも 1 行記録し、外部の sftp-server に渡す。
#   記録の形は「時刻<TAB>文」と、番号つきの「時刻<TAB>pid=… ppid=… port=…<TAB>文」のどちらも読む)。
#   いまのテスト用 sshd (ForceCommand internal-sftp) は SFTP だけを許す。SFTP でない要求 (アプリのコマンド) は、sshd が internal-sftp を
#   起動せずに断る (OpenSSH の session.c。標準出力に「This service allows sftp connections only.」、終了コード 1。2026-11-27 に実物で確認)。
#   sshd のログには「Starting session: forced-command (config) 'internal-sftp …'」と Close session だけが出て、journal には何も出ない
#   (以前の説明「SFTP のセッションとして始まり、記録 1 組に対応する」は誤り)。そこで、断った要求の数 (アプリのログにある
#   「名前だけの一覧を試しました」などのコマンドの試みの数) を --refused N で渡す (始まり = SFTP の記録の組 + N)。
# - SFTP の個々の操作は internal-sftp (audit-command.sh を通るときは sftp-server) が syslog へ出すので、journal から読む
#   (journald は短時間に大量のログが来ると一部を捨てることがある。捨てていれば判定不能)。
# - 試験用に、読むファイルを環境変数で差し替えられる: SSHD_LOG / SFTP_LOG (journal の代わりの文字のファイル) / COMMAND_LOG。
#
# 終了コード: 0 = 合格、1 = 不合格、2 = 判定不能 (ログが取れていない・欠けている・対応が付かない)。不合格の操作が見つかれば、判定不能より不合格を優先する。
set -uo pipefail

since=""
dir=""
from=""
cfrom=0
refused=0
L="${SSHD_LOG:-$HOME/sftpwatcher-test/log/sshd.log}"
C="${COMMAND_LOG:-$HOME/sftpwatcher-test/log/commands.log}"
if [ $# -gt 0 ] && [ "${1#--}" = "$1" ]; then
  since="$1"; shift
fi
while [ $# -gt 0 ]; do
  case "$1" in
    --since) since="$2"; shift 2 ;;
    --dir) dir="$2"; shift 2 ;;
    --commands) C="$2"; shift 2 ;;
    --from-line) from="$2"; shift 2 ;;
    --commands-from-line) cfrom="$2"; shift 2 ;;
    --refused) refused="$2"; shift 2 ;;
    *) echo "使い方: $0 [いつ以降] [--since いつ以降] [--from-line sshd のログの行数] [--commands-from-line 記録の行数] [--dir フォルダ] [--commands コマンドの記録] [--refused 断った要求の数]" >&2; exit 2 ;;
  esac
done

J="$(mktemp)"; S="$(mktemp)"; R="$(mktemp)"; H="$(mktemp)"
trap 'rm -f "$J" "$S" "$R" "$H"' EXIT
bad=0
unknown=0
why() { echo "判定不能の理由: $*"; unknown=1; }

if [ -n "${SFTP_LOG:-}" ]; then
  cp "$SFTP_LOG" "$J"
else
  journalctl -t internal-sftp -t sftp-server --no-pager -o cat ${since:+--since "$since"} > "$J" 2>/dev/null
fi

if [ ! -f "$L" ]; then
  echo "sshd のログ ($L) がありません。"; echo "結果: 判定不能"; exit 2
fi
tail -n "+$(( ${from:-0} + 1 ))" "$L" > "$S"
if [ -n "$since" ] && [ -z "$from" ]; then
  why "--since を指定したときは、sshd のログの範囲も --from-line で指定してください (sshd のログには時刻が無く、範囲が揃いません)"
elif [ -z "$since" ] && [ -n "$from" ]; then
  why "--from-line を指定したときは、journal の範囲も --since で指定してください"
fi

echo "sshd のログ: $(wc -l < "$S") 行${from:+ ($from 行目より後)} / SFTP の操作の記録: $(wc -l < "$J") 行${since:+ ($since 以降)}"

echo "--- セッション開始の種類"
grep -h "Starting session" "$S" | sed -E 's/ for .*//; s/^.*Starting session: //' | sort | uniq -c

echo "--- SFTP 操作の件数"
for op in 'session opened' 'session closed' 'opendir "' 'closedir "' 'open "' 'close "' 'remove name' 'rename old' 'posix-rename' 'mkdir name' 'rmdir name' 'set "' 'symlink' 'hardlink' 'fsync'; do
  printf '%8d  %s\n' "$(grep -c -- "$op" "$J")" "$op"
done

echo "--- open のフラグ"
grep -ho 'flags [A-Z,]* mode' "$J" | sort | uniq -c

if [ -z "${SFTP_LOG:-}" ]; then
  suppressed=$(journalctl --no-pager -o cat ${since:+--since "$since"} 2>/dev/null | grep -c "Suppressed .* messages")
  echo "--- journald が捨てたログ: $suppressed 回"
  [ "$suppressed" -gt 0 ] && why "journald がログを捨てています (SFTP の操作の記録が欠けているかもしれません)"
  # ⚠ 「Suppressed」は journald 自身 (system) の記録なので、adm・systemd-journal の組に入っていないユーザーには見えない
  #   (2026-11-27 に WSL の試験用のユーザーで確認: 0 行)。見えなければ、上の数は根拠にならないので、そう書いておく。
  if [ -z "$(journalctl -q -u systemd-journald -n 1 --no-pager 2>/dev/null)" ]; then
    echo "    (注: このユーザーには journald 自身の記録が見えないので、捨てたかどうかはこの数では分かりません。下の対の照合で補います)"
  fi
fi
# ログの欠けの手掛かり: open と close、opendir と closedir は対になるはず (sftp-server は終わるときに開いたままのものも close と書く)。
# sftp-server は open・opendir を試す前に書くので、すぐ次の行が「sent status …」(失敗。例: No such file) のものは開いていない。数えない。
# (この台本の入力には pid が無いので、同時に動くセッションの行が間に入ると、失敗した open を数えてしまい、判定不能の側に倒れる)
for pair in 'open "|close "' 'opendir "|closedir "'; do
  a1=$(awk -v p="${pair%%|*}" 'index($0, p) == 1 { if (pend) n++; pend = 1; next } pend && /^sent status/ { pend = 0; next } { if (pend) n++; pend = 0 } END { if (pend) n++; print n + 0 }' "$J")
  a2=$(grep -c -- "^${pair##*|}" "$J")
  [ "$a1" -ne "$a2" ] && why "「${pair%%|*}」$a1 件 (失敗したものを除く) と「${pair##*|}」$a2 件が対になっていません (ログの欠けの疑い)"
done

# 禁止の操作があるかどうかの判定と、説明のために先頭 5 行を出すことを分ける。
# (「grep | head -5 | grep」の成否で判定すると、一致が多いときに head が先に閉じて上流が SIGPIPE で終わり、pipefail の下で
#  失敗の印を付け損ねる。r4-out.md 4 章。) 一致した行はファイルに全部書き出し、その行数で判定する。
# forbid <説明>: 一致した行のファイル ($H) に 1 行でもあれば不合格の印を付け、件数と先頭 5 行を出す。
# (パイプの最後に置くと別のシェルで動き、bad=1 が戻らないので、grep の出力は先に $H へ書いておく)
forbid() {
  local n
  n=$(wc -l < "$H")
  if [ "$n" -gt 0 ]; then
    bad=1
    echo "--- 不合格: $1 ($n 行。先頭 5 行)"
    head -5 "$H"
  fi
}

# ---- SFTP の書き込み系の操作
grep -hE 'flags [A-Z,]*(WRITE|CREATE|TRUNCATE|APPEND|EXCL)' "$J" > "$H"; forbid "書き込み用の open"
grep -hE '^(remove name|rename old|posix-rename|mkdir name|rmdir name|set "|symlink|hardlink)' "$J" > "$H"; forbid "削除・改名・フォルダの作成と削除・属性の変更・リンクの作成"
grep -hE 'written [1-9]' "$J" > "$H"; forbid "書き込んだバイト数"

# ---- セッションの種類: SFTP (subsystem / 強制の internal-sftp)、audit-command.sh を通るもの、コマンドの実行 (command) のほかは不合格 (シェル・端末など)
sftp_re="Starting session: (subsystem 'sftp'|forced-command \(config\) 'internal-sftp)"
audit_re="Starting session: forced-command \(config\) '[^']*audit-command\.sh"
command_re="Starting session: command "
grep -h "Starting session" "$S" | grep -vE "$sftp_re|$audit_re|$command_re" > "$H"; forbid "SFTP・コマンド以外のセッション (シェル・端末など)"
sessions=$(grep -c "Starting session" "$S")
sftp_sessions=$(grep -cE "$sftp_re" "$S")
recorded_sessions=$(( $(grep -cE "$audit_re" "$S") + $(grep -cE "$command_re" "$S") ))

# ---- コマンドの記録 (audit-command.sh が書く「時刻<TAB>文」の 1 行 = 1 セッション)。定型の名前だけの一覧だけを認める。
quoted="'(?:[^']|'\\\\'')*'"
find_form="printf 'SFTPW-BEGIN-([0-9A-Za-z]+)\\\\0' && env LC_ALL=C find -H ($quoted) -mindepth 1 -maxdepth 1 -printf '%f\\\\0' && printf 'SFTPW-END-\\1\\\\0'"
ls_form="printf 'SFTPW-BEGIN-([0-9A-Za-z]+)\\\\n' && env LC_ALL=C ls -f ($quoted) && printf 'SFTPW-END-\\1\\\\n'"
# 監視したフォルダを、アプリと同じ書き方 (単一引用符で囲み、中の ' は '\'' にする) にしたもの。
expected="'$(printf '%s' "$dir" | sed "s/'/'\\\\''/g")'"
allowed=0
records=0
sftp_records=0
if [ -f "$C" ]; then
  tail -n "+$(( cfrom + 1 ))" "$C" > "$R"
  echo "--- コマンドの記録 ($C$( [ "$cfrom" -gt 0 ] && printf '、%s 行目より後' "$cfrom"))"
  if [ -s "$C" ] && [ -n "$(tail -c 1 "$C")" ]; then
    why "コマンドの記録の最後の行が、途中で切れています"
  fi

  while IFS= read -r line; do
    records=$((records + 1))
    ts="${line%%$'\t'*}"
    text="${line#*$'\t'}"
    # audit-command.sh の新しい形は「時刻<TAB>pid=… ppid=… port=…<TAB>文」。番号の欄は、ここでは読み飛ばす (match-sessions.py が使う)。
    if [[ "$text" =~ ^pid=[0-9]+\ ppid=[0-9]+\ port=[0-9]+$'\t' ]]; then
      text="${text#*$'\t'}"
    fi
    if [ "$ts" = "$line" ] || ! [[ "$ts" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$ ]] || [ -z "$text" ]; then
      why "形の崩れた記録 (時刻<TAB>文 でない、または文が空): $line"
      continue
    fi

    case "$text" in
      "(SFTP)"*)
        sftp_records=$((sftp_records + 1)) ;;
      "(シェルの要求: 拒否)")
        echo "シェルの要求: $line"; bad=1 ;;
      *)
        # (パイプでなく here-string で渡す。grep -q が先に終わっても、書き手が SIGPIPE で失敗しない)
        if grep -qxP -- "$find_form" <<< "$text" || grep -qxP -- "$ls_form" <<< "$text"; then
          target=$(grep -oP -m1 -- "(?<=find -H |ls -f )$quoted" <<< "$text")
          if [ -n "$dir" ] && [ "$target" != "$expected" ]; then
            echo "対象のフォルダが違うコマンド: $text"; bad=1
          else
            allowed=$((allowed + 1))
          fi
        else
          echo "定型でないコマンド: $text"; bad=1
        fi ;;
    esac
  done < "$R"
  echo "記録 $records 行 (うち SFTP $sftp_records 行、定型の名前だけの一覧 $allowed 行)"
fi

# ---- セッションと記録の 1 対 1
if [ "$recorded_sessions" -gt 0 ] && [ ! -f "$C" ]; then
  why "コマンドの記録の要るセッションが $recorded_sessions 件ありますが、コマンドの記録 ($C) がありません (sshd は文をログに書きません)"
elif [ "$records" -ne "$recorded_sessions" ]; then
  why "コマンドの記録 $records 行が、記録の要るセッション (audit-command.sh を通るもの・command) $recorded_sessions 件と合いません"
fi

opened=$(grep -c "session opened for local user" "$J")
closed=$(grep -c "session closed for local user" "$J")
if [ "$refused" -gt "$sftp_sessions" ]; then
  why "--refused $refused が、internal-sftp を強制するセッション $sftp_sessions 件より多い"
fi
if [ "$opened" -ne $(( sftp_sessions + sftp_records - refused )) ]; then
  why "SFTP の操作の記録の始まり (session opened) $opened 件が、SFTP のセッション $(( sftp_sessions + sftp_records )) 件 − 断った要求 (--refused) $refused 件と合いません"
fi
if [ "$closed" -ne "$opened" ]; then
  why "SFTP の操作の記録のうち、終わり (session closed) の無いものがあります (始まり $opened 件・終わり $closed 件。途中で切れた、またはまだ接続中)"
fi

# 読み取りの操作そのものが記録されていなければ、ログが取れていない (journal を読めない、古いログが消えた、など)。
# その状態で「書き込みは 0 件」と言っても根拠にならないので、合格にはしない。
reads=$(grep -c 'flags READ' "$J")
if [ "$reads" -eq 0 ]; then why "読み取りの操作 (open … flags READ) が記録にありません"; fi
if [ "$sessions" -eq 0 ]; then why "セッションが sshd のログにありません"; fi

if [ "$bad" = 0 ] && [ "$unknown" = 1 ]; then
  echo "結果: 判定不能 — 上の理由で、セッションと記録を 1 対 1 に対応付けられません"
  exit 2
fi

if [ "$bad" = 0 ]; then
  echo "結果: 合格 — セッション $sessions 件 (SFTP $(( sftp_sessions + sftp_records - refused )) 件・断った要求 $refused 件・定型の名前だけの一覧 $allowed 件) をすべて記録に対応付けました。読み取りの open $reads 件。書き込み系の操作・そのほかのコマンド・シェルは 0 件"
else
  echo "結果: 不合格 — 上に示した操作・コマンドが見つかりました"
fi
exit $bad
