#!/usr/bin/env python3
"""開発用 (受入 T15): SSH のセッションを 1 つずつ、生のログに対応付けて、「サーバーを書き換えていない」ことを判定する。

check-readonly.sh は種類ごとの件数を照合する (あるセッションの記録の欠けを、別のセッションの重複が埋めた場合は区別できない)。
この台本は、接続 (クライアントの port)・セッション (sshd の id)・子プロセス (pid) で、1 つずつ結ぶ。

形 1: audit — コマンドを許すサーバー (ForceCommand に audit-command.sh。sshd は LogLevel DEBUG1・-E のログ)
  sshd のログ     「Starting session: … from <addr> port P id S」
                  「debug1: session_exit_message: session S channel C pid X …」 (セッションの子プロセス X)
                  「debug1: session_input_channel_req: session S req R」         (要求の種類。port が無いので件数だけ)
                  「User child is on pid Y」                                    (接続ごとの sshd の子)
  コマンドの記録   「時刻<TAB>pid=X ppid=Y port=P<TAB>文」 (audit-command.sh)
  journal         sftp-server[X] の操作 (SFTP のセッションは、audit-command.sh が exec した sftp-server。pid は X のまま)
  結び方: 記録 (X, Y, P) ↔ sshd の「pid X」の終わり (S) ↔ sshd の「port P id S」の始まり ↔ journal の [X]。
          接続ごとに、始まりの (port, id) の組と、記録から辿った (port, id) の組が、重複も含めて一致すること。

形 2: internal — SFTP だけのサーバー (ForceCommand internal-sftp。sshd は VERBOSE。いまのテスト用 sshd)
  sshd のログ     「Starting session: … port P id S」「Close session: … port P id S」
  控え (--ss)     poll-sessions.sh が試験の間に取ったもの: 「時刻 conn P pid,pid…」(ss) と「時刻 proc X 親 題名」(/proc)
  journal         internal-sftp[X] (X は「sshd: <user>@internal-sftp」。その親が、接続ごとの sshd の子)
  結び方: journal の [X] → 親 (控え) → 接続の port (控え) → sshd の「port P」の始まりの件数と、session opened/closed の件数。
          internal-sftp はセッションごとに 1 つのプロセスなので、[X] ごとに opened 1・closed 1。
  SFTP でない要求 (コマンド・シェル) は、sshd が internal-sftp を起動せずに断る (OpenSSH の session.c: 標準出力に
  「This service allows sftp connections only.」、終了コード 1。sshd のログ (VERBOSE) には始まりと Close session だけが出て、
  journal には何も出ない)。そこで接続ごとに「始まり − SFTP のプロセス」を「断った要求」と数え、--expect-refused N
  (アプリのログにある、その時間帯のコマンドの試みの数) と照らす。sshd のログに要求の種類が出ないので、断った要求の 1 つずつは、
  接続の中の順番とアプリのログの順番で対応付ける (この台本では件数の照合)。
  --only-dir D を付けると、SFTP の操作で D (の下) に触れた接続だけを判定し、ほかの接続 (同じサーバーを使うほかの試験) は
  件数だけ示す。

共通: SFTP の書き込み系の操作 (書き込み用の open、remove、rename、mkdir、rmdir、属性の変更、リンクの作成、書き込んだバイト数)・
      定型の名前一覧でないコマンド・シェル・端末の要求は不合格。対応の付かないセッション・プロセス、opened/closed や open/close の
      数が合わないセッション (ログの欠け・途中で切れた) は判定不能。
⚠ 限界: journald が捨てたログ (Suppressed) は、一般のユーザーには見えない (journald 自身の記録は system のもの)。代わりに、
      セッションごとに opened と closed が 1 つずつ・open と close・opendir と closedir の数が合うことを確かめる
      (捨てられた行が、ちょうど対になって消えた場合は分からない)。

使い方:
  journalctl -q -o json -t sftp-server --since "<試験の前>" > j.json            (internal なら -t internal-sftp)
  match-sessions.py audit --sshd-log <-E のログ> [--from-line N] --commands <記録> [--commands-from-line N] --journal j.json [--dir D] [--table 表.tsv]
  match-sessions.py internal --sshd-log <sshd.log> --from-line N --ss <控え> --journal j.json [--only-dir D] [--expect-refused N] [--table 表.tsv]
終了コード: 0 = 合格、1 = 不合格、2 = 判定不能 (不合格の操作があれば、判定不能より不合格を優先)。
"""
import argparse
import collections
import json
import re
import sys

START = re.compile(r"Starting session: (.*) for (\S+) from (\S+) port (\d+) id (\d+)")
CLOSE = re.compile(r"Close session: user (\S+) from (\S+) port (\d+) id (\d+)")
EXIT = re.compile(r"session_exit_message: session (\d+) channel (\d+) pid (\d+)")
REQ = re.compile(r"session_input_channel_req: session (\d+) req (\S+)")
CHILD = re.compile(r"User child is on pid (\d+)")
RECORD = re.compile(r"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ)\tpid=(\d+) ppid=(\d+) port=(\d+)\t(.+)$")
SFTP_KIND = re.compile(r"^(subsystem 'sftp'|forced-command \(config\) 'internal-sftp)")
AUDIT_KIND = re.compile(r"^forced-command \(config\) '[^']*audit-command\.sh")

WRITE_OPS = [
    ("書き込み用の open", re.compile(r"flags [A-Z,]*(WRITE|CREATE|TRUNCATE|APPEND|EXCL)")),
    ("削除・改名・フォルダの作成と削除・属性の変更・リンクの作成",
     re.compile(r"^(remove name|rename old|posix-rename|mkdir name|rmdir name|set \"|symlink|hardlink)")),
    ("書き込んだバイト数", re.compile(r"written [1-9]")),
]
QUOTED = r"'(?:[^']|'\\'')*'"
FIND_FORM = re.compile(r"printf 'SFTPW-BEGIN-([0-9A-Za-z]+)\\0' && env LC_ALL=C find -H (" + QUOTED
                       + r") -mindepth 1 -maxdepth 1 -printf '%f\\0' && printf 'SFTPW-END-\1\\0'")
LS_FORM = re.compile(r"printf 'SFTPW-BEGIN-([0-9A-Za-z]+)\\n' && env LC_ALL=C ls -f (" + QUOTED
                     + r") && printf 'SFTPW-END-\1\\n'")
BAD_REQUESTS = {"shell": "シェル", "pty-req": "端末", "x11-req": "X11", "auth-agent-req@openssh.com": "エージェント転送"}


class Verdict:
    def __init__(self):
        self.bad = []
        self.unknown = []

    def fail(self, text):
        self.bad.append(text)

    def why(self, text):
        self.unknown.append(text)

    def code(self):
        return 1 if self.bad else (2 if self.unknown else 0)


def read_lines(path, start=0):
    with open(path, encoding="utf-8", errors="replace") as f:
        lines = f.read().split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    return lines[start:]


def read_journal(path):
    """journalctl -o json の出力 → {pid: [(時刻 µs, ident, 文)]}。"""
    by_pid = collections.defaultdict(list)
    for line in read_lines(path):
        if not line.strip():
            continue
        d = json.loads(line)
        msg = d.get("MESSAGE", "")
        if isinstance(msg, list):  # UTF-8 でない文は数の並びで来る
            msg = bytes(msg).decode("utf-8", "replace")
        by_pid[int(d["_PID"])].append((int(d.get("__REALTIME_TIMESTAMP", 0)), d.get("SYSLOG_IDENTIFIER", ""), msg))
    return by_pid


def quote_dir(d):
    return "'" + d.replace("'", "'\\''") + "'"


def check_ops(pid, msgs, v, label):
    """1 つの SFTP のセッション (プロセス) の操作を数え、書き込み系を探し、対の数を確かめる。"""
    c = collections.Counter()
    texts = [t for _, _, t in msgs]
    for i, t in enumerate(texts):
        for key, prefix in (("opened", "session opened"), ("closed", "session closed"), ("opendir", 'opendir "'),
                            ("closedir", 'closedir "'), ("open", 'open "'), ("close", 'close "')):
            if t.startswith(prefix):
                # sftp-server は open・opendir を試す前に書く。すぐ後が「sent status …」(失敗) なら、開いていないので対に数えない。
                if key in ("open", "opendir") and i + 1 < len(texts) and texts[i + 1].startswith("sent status"):
                    c["failed " + key] += 1
                else:
                    c[key] += 1
        if "flags READ" in t and t.startswith('open "'):
            c["read"] += 1
        for name, rx in WRITE_OPS:
            if rx.search(t):
                v.fail(f"{label}: {name}: {t}")
                c["write"] += 1
    if c["opened"] != 1 or c["closed"] != 1:
        v.why(f"{label}: session opened {c['opened']} 件・closed {c['closed']} 件 (1 つずつのはず。ログの欠け・途中で切れた・まだ接続中)")
    if c["open"] != c["close"] or c["opendir"] != c["closedir"]:
        v.why(f"{label}: open {c['open']}・close {c['close']}・opendir {c['opendir']}・closedir {c['closedir']} が対になっていない (ログの欠け)")
    return c


def check_command(text, d, v, label):
    m = FIND_FORM.fullmatch(text) or LS_FORM.fullmatch(text)
    if not m:
        v.fail(f"{label}: 定型でないコマンド: {text}")
        return False
    if d is not None and m.group(2) != quote_dir(d):
        v.fail(f"{label}: 対象のフォルダが違うコマンド: {text}")
        return False
    return True


def audit(a):
    v = Verdict()
    sshd = read_lines(a.sshd_log, a.from_line)
    starts, exits, reqs, children = [], {}, collections.Counter(), set()
    for i, line in enumerate(sshd, a.from_line + 1):
        if m := START.search(line):
            starts.append({"kind": m.group(1), "port": int(m.group(4)), "sid": int(m.group(5)), "line": i})
        elif m := EXIT.search(line):
            pid = int(m.group(3))
            if pid in exits:
                v.why(f"sshd のログに、同じ子プロセス {pid} の終わりが 2 回あります")
            exits[pid] = {"sid": int(m.group(1)), "line": i}
        elif m := REQ.search(line):
            reqs[m.group(2)] += 1
        elif m := CHILD.search(line):
            children.add(int(m.group(1)))

    records, malformed = [], 0
    for i, line in enumerate(read_lines(a.commands, a.commands_from_line), a.commands_from_line + 1):
        m = RECORD.match(line)
        if not m:
            malformed += 1
            v.why(f"記録の {i} 行目が「時刻<TAB>pid=… ppid=… port=…<TAB>文」の形でない: {line[:200]}")
            continue
        records.append({"ts": m.group(1), "pid": int(m.group(2)), "ppid": int(m.group(3)), "port": int(m.group(4)),
                        "text": m.group(5), "line": i})
    journal = read_journal(a.journal)

    for s in starts:
        if not AUDIT_KIND.match(s["kind"]):
            v.fail(f"audit-command.sh を通らないセッション: {s['kind']} (port {s['port']} id {s['sid']}、sshd のログの {s['line']} 行目)")
    for req, n in reqs.items():
        if req in BAD_REQUESTS:
            v.fail(f"{BAD_REQUESTS[req]}の要求 ({req}) が {n} 件")
    if reqs["exec"] + reqs["subsystem"] + reqs["shell"] != len(starts):
        v.why(f"要求 (exec {reqs['exec']}・subsystem {reqs['subsystem']}・shell {reqs['shell']}) の合計が、セッションの始まり {len(starts)} 件と合いません")

    # 記録 → 子プロセスの終わり → (port, id)
    rows = []
    by_pid = collections.Counter(r["pid"] for r in records)
    for pid, n in by_pid.items():
        if n > 1:
            v.why(f"記録に、同じ pid {pid} の行が {n} 行あります")
    linked = collections.defaultdict(collections.Counter)
    ppid_of_port = collections.defaultdict(set)
    reads = 0
    allowed = 0
    for r in records:
        label = f"port {r['port']} pid {r['pid']} (記録 {r['line']} 行目)"
        ppid_of_port[r["port"]].add(r["ppid"])
        if r["ppid"] not in children:
            v.why(f"{label}: 親 {r['ppid']} が、sshd のログの「User child is on pid」にありません")
        e = exits.get(r["pid"])
        if e is None:
            v.why(f"{label}: sshd のログに、この子プロセスの終わり (session_exit_message … pid {r['pid']}) がありません")
            sid = None
        else:
            sid = e["sid"]
            linked[r["port"]][sid] += 1
        msgs = journal.get(r["pid"], [])
        kind = "SFTP" if r["text"].startswith("(SFTP)") else ("シェル" if r["text"] == "(シェルの要求: 拒否)" else "コマンド")
        ops = collections.Counter()
        if kind == "SFTP":
            ops = check_ops(r["pid"], msgs, v, label)
            reads += ops["read"]
        else:
            if msgs:
                v.why(f"{label}: SFTP でないセッションなのに、journal に sftp-server[{r['pid']}] の行が {len(msgs)} 行あります")
            if kind == "シェル":
                v.fail(f"{label}: シェルの要求 (拒否した)")
            elif check_command(r["text"], a.dir, v, label):
                allowed += 1
        rows.append([r["port"], "" if sid is None else sid, r["pid"], r["ppid"], kind, r["ts"],
                     ops["read"], ops["opendir"], ops["write"], len(msgs), r["text"][:160]])

    for pid in exits:
        if pid not in by_pid:
            v.why(f"sshd のログのセッションの子プロセス {pid} (session {exits[pid]['sid']}) に、記録がありません")
    for pid in journal:
        if pid not in by_pid:
            v.why(f"journal の sftp-server[{pid}] に、記録がありません")

    started = collections.defaultdict(collections.Counter)
    for s in starts:
        started[s["port"]][s["sid"]] += 1
    for port in sorted(set(started) | set(linked)):
        if started[port] != linked[port]:
            v.why(f"port {port}: sshd の始まりの id {dict(started[port])} と、記録から辿った id {dict(linked[port])} が合いません")
    seen_ppid = {}
    for port, ppids in ppid_of_port.items():
        if len(ppids) != 1:
            v.why(f"port {port}: 記録の親が 1 つでない {sorted(ppids)}")
        for p in ppids:
            if p in seen_ppid and seen_ppid[p] != port:
                v.why(f"親 {p} が、port {seen_ppid[p]} と port {port} の両方にあります")
            seen_ppid[p] = port
    if not starts:
        v.why("セッションが sshd のログにありません")
    if reads == 0:
        v.why("読み取りの操作 (open … flags READ) が記録にありません")

    header = ["port", "id", "pid", "ppid", "種類", "時刻", "読み取りの open", "opendir", "書き込み系", "journal の行", "文"]
    summary = (f"セッション {len(starts)} 件 (接続 {len(started)} 本)・記録 {len(records)} 行 (SFTP {sum(1 for r in rows if r[4] == 'SFTP')}・"
               f"定型の名前一覧 {allowed}・形の崩れ {malformed})・sshd の子プロセスの終わり {len(exits)} 件・journal のプロセス {len(journal)} 個・"
               f"要求 {dict(reqs)}・読み取りの open {reads} 件")
    return v, header, rows, summary


def internal(a):
    v = Verdict()
    sshd = read_lines(a.sshd_log, a.from_line)
    starts, closes = [], collections.Counter()
    for i, line in enumerate(sshd, a.from_line + 1):
        if m := START.search(line):
            starts.append({"kind": m.group(1), "port": int(m.group(4)), "sid": int(m.group(5)), "line": i})
        elif m := CLOSE.search(line):
            closes[int(m.group(3))] += 1

    conn_pids = collections.defaultdict(set)   # port → 接続ごとの sshd のプロセス
    parent = {}                                # pid → 親
    titles = {}
    for line in read_lines(a.ss):
        f = line.split(" ", 4)
        if len(f) >= 4 and f[1] == "conn":
            conn_pids[int(f[2])].update(int(x) for x in f[3].split(",") if x)
        elif len(f) >= 4 and f[1] == "proc":
            parent[int(f[2])] = int(f[3])
            titles[int(f[2])] = f[4] if len(f) > 4 else ""
    port_of_pid = {}
    for port, pids in conn_pids.items():
        for p in pids:
            if p in port_of_pid and port_of_pid[p] != port:
                v.why(f"sshd のプロセス {p} が、port {port_of_pid[p]} と port {port} の両方に見えます (控えの誤り)")
            port_of_pid[p] = port
    journal = read_journal(a.journal)

    per_port = collections.defaultdict(list)
    orphans = []
    for pid, msgs in journal.items():
        port = port_of_pid.get(parent.get(pid, -1))
        if port is None:
            orphans.append(pid)
        else:
            per_port[port].append(pid)

    started = collections.defaultdict(list)
    for s in starts:
        started[s["port"]].append(s)

    def touches(pids):
        return any(a.only_dir in m for p in pids for _, _, m in journal[p])

    ports = sorted(set(started) | set(per_port))
    mine = [p for p in ports if a.only_dir is None or touches(per_port.get(p, []))]
    others = [p for p in ports if p not in mine]
    rows, reads, refused = [], 0, 0
    for port in mine:
        pids = sorted(per_port.get(port, []), key=lambda p: journal[p][0][0])
        sess = started.get(port, [])
        for s in sess:
            if not SFTP_KIND.match(s["kind"]):
                v.fail(f"port {port} id {s['sid']}: SFTP でないセッション: {s['kind']} (sshd のログの {s['line']} 行目)")
        if len(pids) > len(sess):
            v.why(f"port {port}: journal の internal-sftp のプロセス {len(pids)} 個が、sshd のセッションの始まり {len(sess)} 件より多い")
        else:
            refused += len(sess) - len(pids)
            if len(sess) > len(pids):
                rows.append([port, "", "", "", f"断った要求 {len(sess) - len(pids)} 件", "", 0, 0, 0, 0, "internal-sftp を起動せずに断った (journal に記録なし)"])
        if closes[port] != len(sess):
            v.why(f"port {port}: sshd の Close session {closes[port]} 件が、始まり {len(sess)} 件と合いません (途中で切れた・まだ接続中)")
        for k, pid in enumerate(pids):
            label = f"port {port} internal-sftp[{pid}]"
            ops = check_ops(pid, journal[pid], v, label)
            reads += ops["read"]
            first = journal[pid][0][0] / 1e6
            rows.append([port, sess[k]["sid"] if k < len(sess) else "", pid, parent.get(pid, ""), "SFTP" if ops["opendir"] or ops["open"] else "SFTP (操作なし)",
                         f"{first:.3f}", ops["read"], ops["opendir"], ops["write"], len(journal[pid]), titles.get(pid, "")])
    if a.only_dir is None:
        for pid in orphans:
            v.why(f"journal の internal-sftp[{pid}] を、どの接続にも結べません (控えに親が無い)")
    else:
        for pid in orphans:
            if any(a.only_dir in m for _, _, m in journal[pid]):
                v.why(f"対象のフォルダに触れた internal-sftp[{pid}] を、どの接続にも結べません (控えに親が無い)")
    if not mine:
        v.why("判定する接続がありません")
    if reads == 0:
        v.why("読み取りの操作 (open … flags READ) が記録にありません")
    if refused != a.expect_refused:
        v.why(f"断った要求 (始まりに対応する internal-sftp のプロセスが無いセッション) {refused} 件が、--expect-refused {a.expect_refused} と合いません")
    header = ["port", "id", "pid", "親", "種類", "最初の行 (UNIX 秒)", "読み取りの open", "opendir", "書き込み系", "journal の行", "題名"]
    other_sessions = sum(len(started.get(p, [])) for p in others)
    summary = (f"判定した接続 {len(mine)} 本 (セッション {sum(len(started.get(p, [])) for p in mine)} 件 = internal-sftp のプロセス "
               f"{sum(1 for r in rows if r[2] != '')} 個 + 断った要求 {refused} 件・読み取りの open {reads} 件)。"
               f"対象外の接続 {len(others)} 本 (セッション {other_sessions} 件。ほかの試験)・接続に結べない journal のプロセス {len(orphans)} 個")
    return v, header, rows, summary


def main():
    p = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = p.add_subparsers(dest="mode", required=True)
    for name in ("audit", "internal"):
        s = sub.add_parser(name)
        s.add_argument("--sshd-log", required=True)
        s.add_argument("--from-line", type=int, default=0)
        s.add_argument("--journal", required=True)
        s.add_argument("--dir")
        s.add_argument("--table")
        if name == "audit":
            s.add_argument("--commands", required=True)
            s.add_argument("--commands-from-line", type=int, default=0)
        else:
            s.add_argument("--ss", required=True)
            s.add_argument("--only-dir")
            s.add_argument("--expect-refused", type=int, default=0)
    a = p.parse_args()
    if a.mode == "internal" and a.dir is not None:
        print("internal では --dir は使いません (コマンドは動かない)。対象の接続を絞るには --only-dir", file=sys.stderr)
        return 2
    v, header, rows, summary = audit(a) if a.mode == "audit" else internal(a)
    if a.table:
        with open(a.table, "w", encoding="utf-8") as f:
            f.write("\t".join(header) + "\n")
            for r in rows:
                f.write("\t".join(str(x) for x in r) + "\n")
    print(summary)
    for t in v.bad[:20]:
        print("不合格: " + t)
    if len(v.bad) > 20:
        print(f"(不合格はほかに {len(v.bad) - 20} 件)")
    for t in v.unknown[:20]:
        print("判定不能の理由: " + t)
    if len(v.unknown) > 20:
        print(f"(判定不能の理由はほかに {len(v.unknown) - 20} 件)")
    code = v.code()
    print("結果: " + {0: "合格 — すべてのセッションを 1 つずつ記録に結び付けました。書き込み系・定型でないコマンド・シェルは 0 件",
                     1: "不合格", 2: "判定不能"}[code])
    return code


if __name__ == "__main__":
    sys.exit(main())
