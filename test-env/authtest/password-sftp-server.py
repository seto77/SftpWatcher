#!/usr/bin/env python3
"""開発用: いろいろな認証の方式を模擬する SFTP サーバー (この PC の中だけで動く、試験専用)。

WSL の中のテスト用 sshd は鍵認証しか試せない (管理者権限が無いとパスワードを照合できない) ので、
パスワード認証、キーボード対話 (PAM 風に「Password:」やワンタイムコードを聞いてくる方式)、
複数の方式を順に求める設定 (公開鍵 + パスワード など) を試すために使う。
asyncssh (Python のライブラリ) で動かす。OpenSSH とは別の実装なので、一覧の返し方などが違うサーバーの例にもなる。

  python password-sftp-server.py --root <公開するフォルダ> [--port 2224] [--user tester]
      [--mode <方式>] [--plan <段階の並び>] [--prompt "Password:"] [--hostkey-file <ファイル>]
      [--authorized-key <公開鍵のファイル>] [--banner <文>] [--reject-code-reuse]
      [--max-failures N] [--on-max message|silent] [--password-method-fails] [--stall challenge|result]
      [--prompt-prefix <文>] [--prompt-instruction <文>] [--info-text <文>]
      [--abort-first-auths N] [--refuse-first-seconds N] [--login-timeout N] [--approve-after N]

方式 (--mode。中身は --plan の別名):
  password            SSH の password 方式                                   (plan: password)
  kbdint              対話で「Password:」の 1 問                             (plan: kbd:pw)
  kbdint-otp          対話で「Password:」と「Verification code:」を 1 回で   (plan: kbd:pw+code)
  kbdint-otp-2rounds  対話でパスワードの回とコードの回を分けて 2 回          (plan: kbd:pw/code)
  otp-only            対話でコードだけ                                       (plan: kbd:code)
  pubkey              公開鍵だけ                                             (plan: publickey)
  pubkey+password     公開鍵の後に password 方式                             (plan: publickey,password)
  pubkey+otp          公開鍵の後に対話でコード                               (plan: publickey,kbd:code)
  password+otp        password 方式の後に対話でコード (SSH の方式が 2 つ)    (plan: password,kbd:code)
  kbdint-notice       対話でパスワードの後に、質問 0 件の説明だけの回        (plan: kbd:pw/notice)
  kbdint-newpw        対話でパスワードの後に、新しいパスワードを求める       (plan: kbd:pw/newpw)
  password-expired    password 方式で、パスワードの変更を求める
  either              password 方式でも、対話の「Password:」でも入れる (OpenSSH の既定の形)  (plan: password|kbd:pw/end)
  pam-password        OpenSSH + PAM の形: 対話でパスワード、最後に質問 0 件の空の要求       (plan: kbd:pw/end)
  pam-otp             OpenSSH + PAM の形: パスワードの回、コードの回、最後に空の要求        (plan: kbd:pw/code/end)
  kbdint-approve      対話でパスワードの後に、承認を求める案内。人が承認するまで成功しない  (plan: kbd:pw/approve)

--plan の書き方: 段階を「,」で並べる (前の段階を通ると、次の段階だけを受け付ける = 部分成功)。
  段階 = publickey | password | kbd:<回>/<回>/...    「|」でつなぐと、どれか 1 つを通ればよい。
  回 = pw, code, newpw を「+」でつないだもの (質問)。または notice, info, end (質問 0 件の要求):
       notice = 「スマートフォンで承認してください」の説明、info = --info-text の説明、end = 説明も無い空の要求。
       approve = notice と同じ説明を出し、その後、人が承認するまで (--approve-after の秒数だけ) 結果を返さない。
       --approve-after を大きくすれば「誰も承認しない」、小さくすれば「人がその秒数で承認した」の模擬になる。

OpenSSH (PAM) の動きの模擬 (auth-pam.c の sshpam_query による):
- OpenSSH は 1 回の要求で質問を 1 つしか送らない。認証が通ると、最後に質問 0 件・説明なしの要求を送り、
  クライアントの空の応答を受けてから成功を返す → 回の最後に end を置く (pam-password、pam-otp)。
- 10.0 までの OpenSSH は、PAM の案内文 (PAM_TEXT_INFO) を、次の質問文の前に改行でつないで送る → --prompt-prefix。
  それより後の版は、案内文を質問 0 件の要求として別に送る → 回に info を置く (--info-text)。
- LoginGraceTime (既定 120 秒): 認証が終わらないまま時間が過ぎると、接続を閉じる → --login-timeout。
- 9.8 以降の PerSourcePenalties: 認証を終えずに切れた接続が積もると、しばらくの間、接続を受け付けた直後に
  「Not allowed at this time」と書いて閉じる → --refuse-first-seconds (起動から N 秒間、その形で断る)。

そのほか:
- パスワードは環境変数 SFTPW_TEST_PASSWORD で渡す (引数やログには出さない)。
- コードの正しい値は環境変数 SFTPW_TEST_OTP (「,」区切りで複数)。--reject-code-reuse を付けると、同じコードは 1 回しか通らない。
- --max-failures N: 1 つの接続で認証の失敗が N 回になったら切断する。--on-max message なら OpenSSH と同じ文面
  (Too many authentication failures) を付けて、silent なら何も言わずに切る。
- --password-method-fails: password 方式も受け付けるが、必ず失敗させる (PAM でコードが要るのに password 方式を
  開けたままのサーバーの模擬)。
- --stall challenge: 対話の質問を送らずに黙る。--stall result: 回答を受け取った後、結果を返さずに黙る
  (回線が途中で通じなくなった、またはスマートフォンでの承認をサーバーが待っている状況の模擬)。
- --abort-first-auths N: 起動してから最初の N 本の接続は、認証が始まったところで何も言わずに切る
  (鍵交換は通るが、認証の途中で切れる不調の模擬)。
- 127.0.0.1 でだけ待ち受ける。読み取り専用 (書き込み系の要求は拒否する)。
- --stat-delay-ms N: 一覧 (READDIR) の 1 件ごとと、属性の問い合わせ (STAT・LSTAT) 1 回ごとに N ミリ秒かける
  (一覧を作るのが遅いサーバーの模擬。OpenSSH の sftp-server と同じく、1 本の SFTP セッションの要求は順に処理するので、
  一覧は件数に比例して遅く、名前を指定した STAT は 1 件分だけ遅い)。--delay-control <ファイル> を付けると、
  そのファイルに書いたミリ秒の値を 1 秒ごとに読み直す (同じサーバーのまま、遅さを切り替えるため)。
- --allow-exec: exec で受けたコマンドのうち、このアプリが送る名前だけの一覧の形 (printf の印、env LC_ALL=C、
  find -H <dir> -mindepth 1 -maxdepth 1 -printf '%f\0'、ls -f <dir> を && でつないだもの) だけを、公開するフォルダの下で
  実際に読んで返す (Windows に GNU find は無いので、同じ出力を Python で作る)。それ以外は拒む (終了コード 126)。
  付けなければ、exec の要求そのものを断る。--exec-noise <文>: コマンドの出力の前に案内文を出す (ログイン用のシェルの模擬)。
  --exec-delay-ms N: コマンドの出力の前に N ミリ秒待つ (シェルの準備に時間がかかる模擬)。
  --exec-hang: exec を受けても何も返さない (SFTP だけを許すサーバーで、SFTP のサーバーが入力を待っている状態の模擬)。
- 認証の試行は、方式と成否だけを標準出力に書く (「失敗 (n 回目)」を含む行 = 認証の失敗 1 回、「認証成功」= ログイン 1 回)。
"""
import argparse
import asyncio
import os
import shlex
import sys
import time

import asyncssh

MODES = {
    "password": "password",
    "kbdint": "kbd:pw",
    "kbdint-otp": "kbd:pw+code",
    "kbdint-otp-2rounds": "kbd:pw/code",
    "otp-only": "kbd:code",
    "pubkey": "publickey",
    "pubkey+password": "publickey,password",
    "pubkey+otp": "publickey,kbd:code",
    "password+otp": "password,kbd:code",
    "kbdint-notice": "kbd:pw/notice",
    "kbdint-newpw": "kbd:pw/newpw",
    "password-expired": "password",
    "either": "password|kbd:pw/end",
    "pam-password": "kbd:pw/end",
    "pam-otp": "kbd:pw/code/end",
    "kbdint-approve": "kbd:pw/approve",
}

NOTICE_TEXT = "スマートフォンに通知を送りました。承認してください。"
QUESTIONS = ("pw", "code", "newpw")
NOTICES = ("notice", "info", "end", "approve")


def log(message):
    print(message, flush=True)


def parse_plan(text):
    """「publickey,password|kbd:pw/code」→ [{"publickey": None}, {"password": None, "kbd": [["pw"], ["code"]]}]"""
    plan = []
    for stage in text.split(","):
        alternatives = {}
        for alt in stage.split("|"):
            alt = alt.strip()
            if alt in ("publickey", "password"):
                alternatives[alt] = None
            elif alt.startswith("kbd:"):
                rounds = [r.split("+") for r in alt[4:].split("/")]
                for r in rounds:
                    for item in r:
                        if item not in QUESTIONS + NOTICES:
                            sys.exit(f"--plan の回に使えるのは {', '.join(QUESTIONS + NOTICES)} です: {item}")
                    if any(item in NOTICES for item in r) and len(r) != 1:
                        sys.exit(f"質問 0 件の要求 ({', '.join(NOTICES)}) は、それだけで 1 回にしてください: {'+'.join(r)}")
                alternatives["kbd"] = rounds
            else:
                sys.exit(f"--plan の段階が分かりません: {alt}")
        plan.append(alternatives)
    return plan


def describe_plan(plan):
    def one(kind, rounds):
        return kind if rounds is None else "kbd:" + "/".join("+".join(r) for r in rounds)

    return " → ".join("|".join(one(k, r) for k, r in stage.items()) for stage in plan)


class Delay:
    """1 件あたりの遅さ (秒)。制御ファイルがあれば、1 秒ごとに読み直す。"""

    def __init__(self, ms, control):
        self._seconds = ms / 1000.0
        self._control = control
        self._read_at = 0.0

    def seconds(self):
        if self._control:
            now = time.monotonic()
            if now - self._read_at >= 1.0:
                self._read_at = now
                try:
                    with open(self._control, encoding="ascii") as f:
                        self._seconds = float(f.read().strip() or 0) / 1000.0
                except (OSError, ValueError):
                    pass
        return self._seconds


class ReadOnlySftp(asyncssh.SFTPServer):
    """読み取りだけを許す。--stat-delay-ms があれば、一覧の 1 件ごと・属性の問い合わせ 1 回ごとに遅らせる。"""

    def __init__(self, chan, root, delay=None):
        super().__init__(chan, chroot=root)
        self._delay = delay
        self._due = None

    async def _pause(self):
        # Windows の待ちの分解能 (約 15 ms) より細かい遅さを、借りを貯めてまとめて待つことで、平均して合わせる。
        # 1 本の SFTP セッションの要求は順に処理される (asyncssh も OpenSSH の sftp-server も) ので、ここで待つと後ろの要求も待つ。
        seconds = self._delay.seconds() if self._delay else 0
        if seconds <= 0:
            return
        now = time.perf_counter()
        if self._due is None or self._due < now:
            self._due = now
        self._due += seconds
        wait = self._due - now
        if wait >= 0.02:
            await asyncio.sleep(wait)

    async def scandir(self, path):
        async for name in super().scandir(path):
            await self._pause()
            yield name

    async def lstat(self, path):
        await self._pause()
        return super().lstat(path)

    async def stat(self, path):
        await self._pause()
        return super().stat(path)

    def _deny(self, *args, **kwargs):
        raise asyncssh.SFTPError(asyncssh.FX_PERMISSION_DENIED, "read-only test server")

    def open(self, path, pflags, attrs):
        if pflags & ~asyncssh.FXF_READ:
            self._deny()
        return super().open(path, pflags, attrs)

    write = setstat = fsetstat = remove = rename = posix_rename = mkdir = rmdir = symlink = link = _deny


def make_server(args, plan, password, codes, authorized, counters, used_codes):
    class Server(asyncssh.SSHServer):
        def connection_made(self, conn):
            counters["connections"] += 1
            self._number = counters["connections"]
            self._conn = conn
            self._stage = 0          # いま求めている段階 (plan の添字)
            self._round = 0          # 対話の何回目か
            self._round_ok = True    # 対話のこれまでの回答が正しいか (最後の回でまとめて判定する。PAM と同じ)
            self._awaiting = False   # 質問を送って回答を待っている
            self._failures = 0
            self._banner_sent = False
            log(f"[{self._number}] 接続")

            # 公開鍵は、署名の検証まで済んだ後で「次の段階へ」を判断したいので、接続側の関数を包む。
            original = conn.validate_public_key

            async def validate_public_key(username, key_data, msg, signature):
                ok = await original(username, key_data, msg, signature)
                if not msg:
                    if not ok:
                        self._fail("publickey (鍵の照会)")
                    return ok
                if not ok:
                    self._fail("publickey (署名)")
                    return False
                return self._pass("publickey")

            conn.validate_public_key = validate_public_key

        def connection_lost(self, exc):
            if self._awaiting:
                log(f"[{self._number}] keyboard-interactive: 質問に未回答のまま切断")
            log(f"[{self._number}] 切断" + (f" ({type(exc).__name__})" if exc else ""))

        def auth_completed(self):
            log(f"[{self._number}] 認証成功")

        # ---- 段階の進行

        def _current(self):
            return plan[self._stage] if self._stage < len(plan) else {}

        def _pass(self, what):
            """いまの段階を通過した。最後の段階なら True (認証成功)。続きがあれば、部分成功を送って False を返す。"""
            self._stage += 1
            self._round = 0
            self._round_ok = True
            if self._stage >= len(plan):
                return True
            log(f"[{self._number}] {what}: 通過 (次の段階: {'|'.join(plan[self._stage])})")
            # asyncssh には部分成功の受け口が無いので、ここで直接送る。この後に呼び出し元が送ろうとする
            # 「失敗」は、認証の処理が済んだ扱いになっていて送られない。
            self._conn.send_userauth_failure(True)
            return False

        def _fail(self, what):
            self._failures += 1
            log(f"[{self._number}] {what}: 失敗 ({self._failures} 回目)")
            if args.max_failures and self._failures >= args.max_failures:
                conn = self._conn
                if args.on_max == "message":
                    log(f"[{self._number}] 失敗が {self._failures} 回になったので切断 (文面あり)")
                    asyncio.get_running_loop().call_soon(
                        lambda: conn.disconnect(asyncssh.DISC_PROTOCOL_ERROR, "Too many authentication failures"))
                else:
                    # 「失敗」の応答も返さずに、その場で切る (認証の失敗を黙って切るサーバーの模擬)。
                    log(f"[{self._number}] 失敗が {self._failures} 回になったので切断 (文面なし)")
                    conn.abort()

        # ---- asyncssh から呼ばれる

        def begin_auth(self, username):
            if self._number <= args.abort_first_auths:
                log(f"[{self._number}] 認証が始まったところで、何も言わずに切る (--abort-first-auths)")
                self._conn.abort()
                return True
            if args.banner and not self._banner_sent:
                self._banner_sent = True
                self._conn.send_auth_banner(args.banner.replace("\\n", "\n") + "\n")
            return True

        def public_key_auth_supported(self):
            return "publickey" in self._current()

        def validate_public_key(self, username, key):
            return authorized is not None and username == args.user and key.public_data == authorized.public_data

        def password_auth_supported(self):
            return "password" in self._current() or (args.password_method_fails and self._stage < len(plan))

        def validate_password(self, username, given):
            if "password" not in self._current():
                self._fail("password 方式 (このサーバーでは常に失敗)")
                return False
            if username != args.user or given != password:
                self._fail("password 方式")
                return False
            if args.mode == "password-expired":
                log(f"[{self._number}] password 方式: パスワードの変更を要求")
                raise asyncssh.PasswordChangeRequired("Your password has expired.")
            return self._pass("password 方式")

        def kbdint_auth_supported(self):
            return "kbd" in self._current()

        def _challenge(self):
            rounds = self._current()["kbd"]
            items = rounds[self._round]
            prompts = []
            instruction = ""
            for item in items:
                if item == "pw":
                    # 10.0 までの OpenSSH は、PAM の案内文を質問文の前に改行でつないで送る。
                    prefix = args.prompt_prefix.replace("\\n", "\n") + "\n" if args.prompt_prefix else ""
                    prompts.append((prefix + args.prompt + " ", False))
                    instruction = args.prompt_instruction or ""
                elif item == "code":
                    prompts.append(("Verification code: ", False))
                elif item == "newpw":
                    instruction = "You are required to change your password immediately."
                    prompts.append(("New password: ", False))
                    prompts.append(("Retype new password: ", False))
                elif item in ("notice", "approve"):
                    instruction = NOTICE_TEXT
                elif item == "info":
                    instruction = args.info_text
            self._awaiting = len(prompts) > 0
            log(f"[{self._number}] keyboard-interactive: {self._round + 1} 回目、質問 {len(prompts)} 個を送信")
            return "", instruction, "en-US", prompts

        async def get_kbdint_challenge(self, username, lang, submethods):
            self._round = 0
            self._round_ok = True
            if args.stall == "challenge":
                log(f"[{self._number}] keyboard-interactive: 質問を送らずに黙る")
                await asyncio.sleep(3600)
            return self._challenge()

        async def validate_kbdint_response(self, username, responses):
            self._awaiting = False
            if args.stall == "result":
                log(f"[{self._number}] keyboard-interactive: 回答を受け取ったが、結果を返さずに黙る")
                await asyncio.sleep(3600)
            rounds = self._current().get("kbd")
            if rounds is None:
                return False
            if "approve" in rounds[self._round] and self._round_ok:
                # スマートフォンでの承認を待つ形: 案内を出した後、承認されるまで結果を返さない。
                log(f"[{self._number}] 承認の要求 ({args.approve_after:g} 秒後に承認される)")
                await asyncio.sleep(args.approve_after)
                log(f"[{self._number}] 承認された")
            answers = list(responses)
            for item in rounds[self._round]:
                if item in NOTICES:
                    continue
                if item == "newpw":
                    # 新しいパスワードは受け付けない (このアプリが答えてこないことを確かめるための段階)。
                    answers = answers[2:]
                    self._round_ok = False
                    continue
                given = answers.pop(0) if answers else None
                if item == "pw":
                    self._round_ok &= given == password
                elif item == "code":
                    good = given in codes and not (args.reject_code_reuse and given in used_codes)
                    if good:
                        used_codes.add(given)
                    elif given in used_codes:
                        log(f"[{self._number}] keyboard-interactive: 使用済みのコード")
                    self._round_ok &= good
            self._round_ok &= username == args.user
            self._round += 1
            if not self._round_ok and all(item in NOTICES for r in rounds[self._round:] for item in r):
                # 残りは質問 0 件の要求だけ。PAM と同じく、失敗が決まったら (最後の空の要求は送らずに) 失敗を返す。
                self._fail("keyboard-interactive")
                return False
            if self._round < len(rounds):
                return self._challenge()
            if not self._round_ok:
                self._fail("keyboard-interactive")
                return False
            return self._pass("keyboard-interactive")

    return Server


async def refuse_for(port, seconds):
    """OpenSSH の PerSourcePenalties・MaxStartups と同じ形で断る: 受け付けた直後に 1 行書いて閉じる (SSH の名乗りは送らない)。"""
    refused = 0

    async def handle(reader, writer):
        nonlocal refused
        refused += 1
        log(f"[断り {refused}] 接続を受け付けた直後に閉じる (Not allowed at this time)")
        writer.write(b"Not allowed at this time\r\n")
        try:
            await writer.drain()
        except ConnectionError:
            pass
        writer.close()

    server = await asyncio.start_server(handle, "127.0.0.1", port)
    log(f"断り中: 127.0.0.1:{port} ({seconds} 秒間)")
    await asyncio.sleep(seconds)
    server.close()
    await server.wait_closed()


def run_allowed(command, root):
    """名前だけの一覧の形のコマンドだけを、公開するフォルダの下で読んで、出力 (bytes) を返す。形が違えば None。

    戻り値: (標準出力, 標準エラー, 終了コード)。コマンドを && でつないだ順に実行し、失敗したところで止める (シェルと同じ)。
    """
    try:
        tokens = shlex.split(command, posix=True)
    except ValueError:
        return None
    if not tokens:
        return None
    steps = [[]]
    for token in tokens:
        if token == "&&":
            steps.append([])
        else:
            steps[-1].append(token)
    out = bytearray()

    def local_dir(path):
        if not path.startswith("/") or any(part == ".." for part in path.split("/")):
            return None
        return os.path.join(root, *[p for p in path.split("/") if p])

    def names_of(path):
        local = local_dir(path)
        if local is None or not os.path.isdir(local):
            return None
        return sorted(os.listdir(os.fsencode(local)))

    plans = []
    for step in steps:
        if step and step[0] == "env":
            if len(step) < 2 or step[1] != "LC_ALL=C":
                return None
            step = step[2:]
        if len(step) == 2 and step[0] == "printf":
            fmt = step[1]
            if fmt.endswith("\\0"):
                body, end = fmt[:-2], b"\0"
            elif fmt.endswith("\\n"):
                body, end = fmt[:-2], b"\n"
            else:
                return None
            if not body.replace("-", "").isalnum():
                return None
            plans.append(("printf", body.encode("ascii") + end))
        elif step[:1] == ["find"]:
            rest = step[1:]
            if rest[:1] == ["-H"]:
                rest = rest[1:]
            if len(rest) != 7 or rest[1:] != ["-mindepth", "1", "-maxdepth", "1", "-printf", "%f\\0"]:
                return None
            plans.append(("find", rest[0]))
        elif step[:2] == ["ls", "-f"] and len(step) == 3:
            plans.append(("ls", step[2]))
        else:
            return None

    for kind, arg in plans:
        if kind == "printf":
            out += arg
        else:
            names = names_of(arg)
            if names is None:
                return bytes(out), f"{kind}: '{arg}': No such file or directory\n".encode(), 1
            if kind == "find":
                for name in names:
                    out += name + b"\0"
            else:
                out += b".\n..\n"
                for name in names:
                    out += name + b"\n"
    return bytes(out), b"", 0


def make_process_factory(args, root):
    async def handle(process):
        command = process.command
        if isinstance(command, bytes):
            command = command.decode("utf-8", "replace")
        log(f"exec: {command}")
        if args.exec_hang:
            # SFTP だけを許すサーバーで、コマンドの代わりに動いた SFTP のサーバーが、入力を待っている状態の模擬。
            try:
                await process.stdin.read()
            except Exception:
                pass
            log("exec: 入力が閉じられたので終わる")
            process.exit(0)
            return
        if args.exec_delay_ms > 0:
            await asyncio.sleep(args.exec_delay_ms / 1000.0)
        if args.exec_noise:
            process.stdout.write((args.exec_noise.replace("\\n", "\n") + "\n").encode())
        result = run_allowed(command or "", root) if command else None
        if result is None:
            process.stderr.write(b"not allowed on this test server\n")
            process.exit(126)
            return
        stdout, stderr, code = result
        process.stdout.write(stdout)
        if stderr:
            process.stderr.write(stderr)
        process.exit(code)

    return handle


async def main():
    p = argparse.ArgumentParser()
    p.add_argument("--root", required=True)
    p.add_argument("--port", type=int, default=2224)
    p.add_argument("--user", default="tester")
    p.add_argument("--mode", choices=sorted(MODES), default="password")
    p.add_argument("--plan", default=None, help="段階の並び (--mode の代わりに直接書く)")
    p.add_argument("--prompt", default="Password:")
    p.add_argument("--prompt-prefix", default=None, help="パスワードの質問文の前に、改行でつなぐ案内文")
    p.add_argument("--prompt-instruction", default=None, help="パスワードの質問に添える説明文")
    p.add_argument("--info-text", default="Please read the code of conduct before typing.", help="回 info で送る説明文")
    p.add_argument("--hostkey-file", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "hostkey"))
    p.add_argument("--authorized-key", default=None, help="公開鍵の段階で受け付ける公開鍵のファイル")
    p.add_argument("--banner", default=None)
    p.add_argument("--reject-code-reuse", action="store_true")
    p.add_argument("--max-failures", type=int, default=0)
    p.add_argument("--on-max", choices=["message", "silent"], default="message")
    p.add_argument("--password-method-fails", action="store_true")
    p.add_argument("--stall", choices=["challenge", "result"], default=None)
    p.add_argument("--abort-first-auths", type=int, default=0)
    p.add_argument("--refuse-first-seconds", type=float, default=0)
    p.add_argument("--login-timeout", type=float, default=120, help="認証が終わらない接続を閉じるまでの秒数 (OpenSSH の LoginGraceTime)")
    p.add_argument("--approve-after", type=float, default=5, help="回 approve で、案内を出してから承認されるまでの秒数")
    p.add_argument("--stat-delay-ms", type=float, default=0, help="一覧の 1 件ごと・属性の問い合わせ 1 回ごとの遅さ (ミリ秒)")
    p.add_argument("--delay-control", default=None, help="遅さ (ミリ秒) を書いたファイル。1 秒ごとに読み直す")
    p.add_argument("--allow-exec", action="store_true", help="名前だけの一覧の形のコマンドだけを実行する")
    p.add_argument("--exec-noise", default=None, help="コマンドの出力の前に出す案内文")
    p.add_argument("--exec-delay-ms", type=float, default=0, help="コマンドの出力の前に待つ時間 (ミリ秒)")
    p.add_argument("--exec-hang", action="store_true", help="exec を受けても何も返さない")
    args = p.parse_args()

    password = os.environ.get("SFTPW_TEST_PASSWORD")
    codes = [c for c in os.environ.get("SFTPW_TEST_OTP", "").split(",") if c]
    if not password:
        sys.exit("環境変数 SFTPW_TEST_PASSWORD を設定してください。")

    plan = parse_plan(args.plan or MODES[args.mode])
    authorized = None
    if any("publickey" in stage for stage in plan):
        if not args.authorized_key:
            sys.exit("公開鍵の段階があるときは --authorized-key が必要です。")
        authorized = asyncssh.read_public_key(args.authorized_key)

    if not os.path.exists(args.hostkey_file):
        asyncssh.generate_private_key("ssh-ed25519").write_private_key(args.hostkey_file)
    key = asyncssh.read_private_key(args.hostkey_file)
    log(f"ホスト鍵: ssh-ed25519 {key.get_fingerprint('sha256')}")

    if args.refuse_first_seconds > 0:
        await refuse_for(args.port, args.refuse_first_seconds)

    root = os.path.abspath(args.root)
    counters = {"connections": 0}
    used_codes = set()
    delay = Delay(args.stat_delay_ms, args.delay_control)
    extra = {}
    if args.allow_exec or args.exec_hang:
        # コマンドの出力はバイト列のまま返す (名前は NUL 区切りの生のバイト)。
        extra = {"process_factory": make_process_factory(args, root), "encoding": None}
    await asyncssh.create_server(
        make_server(args, plan, password, codes, authorized, counters, used_codes),
        "127.0.0.1",
        args.port,
        server_host_keys=[key],
        login_timeout=args.login_timeout,
        sftp_factory=lambda chan: ReadOnlySftp(chan, os.fsencode(root), delay),
        **extra,
    )
    log(f"待ち受け: 127.0.0.1:{args.port}  方式: {args.plan or args.mode} ({describe_plan(plan)})  ユーザー: {args.user}  公開するフォルダ: {root}"
        + (f"  遅さ: {args.stat_delay_ms:g} ms/件" if args.stat_delay_ms or args.delay_control else "")
        + ("  exec: 名前だけの一覧の形だけ" if args.allow_exec else "  exec: 返さない" if args.exec_hang else ""))
    await asyncio.Event().wait()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
