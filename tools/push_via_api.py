#!/usr/bin/env python3
"""把本地提交推送到 GitHub —— 走 Git Data API，绕开 github.com:443 被墙/被代理拦的情况。

为什么需要它：某些网络环境下 github.com 的 CONNECT 会被代理直接 502，直连与 SSH(22/443)
也不通，但 api.github.com / uploads.github.com 正常。此时 `git push` 全废，而 REST API 还能用。

它做的事和 `git push` 等价：
    blobs -> trees -> commits -> PATCH refs/heads/<branch>
提交信息、作者/提交者姓名与邮箱、作者/提交时间、树结构、父子关系全部原样保留，
生成的 commit SHA 与本地**逐提交一致**（不会凭空造出一条分叉历史）。

用法（在仓库任意子目录下）：
    python tools/push_via_api.py                 # 推 master，基线自动取远端当前头
    python tools/push_via_api.py --branch master --tag v2.0.9.42
    python tools/push_via_api.py --dry-run       # 只列出将要推送的提交，不发请求

鉴权：优先读环境变量 GH_TOKEN / GITHUB_TOKEN，否则调 `gh auth token`（需已 gh auth login）。

前置条件：
    - 远端当前头必须是本地某个提交的祖先（即本地领先远端，可直接快进）。
      如果远端有你本地没有的提交，先 `git fetch` 再合并——本脚本不做 merge/rebase。
    - 不要用它推被改写过、需要 force 的历史：脚本只在树完全一致时才更新分支引用。

注意：版本号第四段由 `git rev-list --count HEAD` 生成，所以每次提交后重新构建都会 +1，
     发布包与 Release tag 应对应同一个提交，发布后再提交文档/工具类改动属正常情况。
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.request

API = "https://api.github.com"
_blob_cache: dict[str, str] = {}


class PushError(RuntimeError):
    pass


# --------------------------------------------------------------------------- git


def git(*args: str, binary: bool = False, check: bool = True):
    proc = subprocess.run(["git", *args], capture_output=True)
    if check and proc.returncode != 0:
        raise PushError(
            f"git {' '.join(args)} 失败：{proc.stderr.decode('utf-8', 'replace').strip()}"
        )
    return proc.stdout if binary else proc.stdout.decode("utf-8", "replace")


def repo_dir() -> str:
    return git("rev-parse", "--show-toplevel").strip()


def remote_slug(repo: str) -> str:
    url = git("-C", repo, "remote", "get-url", "origin").strip()
    m = re.search(r"github\.com[:/]+([^/]+)/([^/]+?)(?:\.git)?$", url)
    if not m:
        raise PushError(f"无法从 origin URL 解析 owner/repo：{url}")
    return f"{m.group(1)}/{m.group(2)}"


# --------------------------------------------------------------------------- http


def token() -> str:
    tok = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if tok:
        return tok.strip()
    try:
        return subprocess.run(
            ["gh", "auth", "token"], capture_output=True, check=True
        ).stdout.decode().strip()
    except Exception as exc:  # noqa: BLE001
        raise PushError("没有可用 token：设置 GH_TOKEN，或先执行 gh auth login") from exc


def api(method: str, path: str, data=None, retries: int = 3):
    body = json.dumps(data).encode("utf-8") if data is not None else None
    last: Exception | None = None
    for attempt in range(1, retries + 1):
        req = urllib.request.Request(API + path, data=body, method=method)
        for key, value in (
            ("Authorization", "Bearer " + token()),
            ("Accept", "application/vnd.github+json"),
            ("X-GitHub-Api-Version", "2022-11-28"),
            ("User-Agent", "altrun-api-push"),
        ):
            req.add_header(key, value)
        if body:
            req.add_header("Content-Type", "application/json")
        try:
            with urllib.request.urlopen(req, timeout=180) as resp:
                raw = resp.read()
                return json.loads(raw) if raw else {}
        except urllib.error.HTTPError as exc:
            detail = exc.read().decode("utf-8", "replace")[:600]
            last = PushError(f"{method} {path} -> HTTP {exc.code}: {detail}")
            if exc.code in (401, 403, 404, 422):
                break  # 重试也没用，直接把原始报文抛出去
        except Exception as exc:  # noqa: BLE001  网络抖动
            last = exc
        if attempt < retries:
            print(f"    第 {attempt} 次请求失败，重试：{str(last)[:160]}")
    raise last  # type: ignore[misc]


# --------------------------------------------------------------------------- 提交对象搬运


def tree_entries(commit: str) -> dict[str, tuple[str, str]]:
    """仓库根相对路径 -> (mode, blob_sha)。--full-tree 必须带：
    不带的话 git 给的是相对当前目录的路径，会和 diff 输出的路径对不上。"""
    out = git("ls-tree", "-r", "-z", "--full-tree", commit)
    entries: dict[str, tuple[str, str]] = {}
    for rec in out.split("\0"):
        if not rec:
            continue
        meta, path = rec.split("\t", 1)
        mode, otype, sha = meta.split()
        if otype != "blob":
            raise PushError(f"{path} 是 {otype}（子模块？），脚本未覆盖这种情况")
        entries[path] = (mode, sha)
    return entries


def changed(commit: str) -> list[tuple[str, str, str]]:
    """解析 `git diff-tree -z` 的 raw 输出（不是 name-status）。

    每条记录形如 ":100644 100644 <old> <new> M\\0<path>\\0"，
    重命名/复制会多带一个旧路径。返回 [(status, old_path, new_path)]。
    """
    out = git("diff-tree", "-r", "-z", "--no-commit-id", commit + "^", commit)
    parts = [p for p in out.split("\0") if p]
    result: list[tuple[str, str, str]] = []
    i = 0
    while i < len(parts):
        status = parts[i].split()[-1]
        if status[:1] in ("R", "C"):
            result.append((status, parts[i + 1], parts[i + 2]))
            i += 3
        else:
            result.append((status, parts[i + 1], parts[i + 1]))
            i += 2
    return result


def upload_blob(repo: str, slug: str, local_sha: str) -> str:
    if local_sha in _blob_cache:
        return _blob_cache[local_sha]
    content = subprocess.run(
        ["git", "-C", repo, "cat-file", "blob", local_sha], capture_output=True, check=True
    ).stdout
    res = api(
        "POST",
        f"/repos/{slug}/git/blobs",
        {"content": base64.b64encode(content).decode("ascii"), "encoding": "base64"},
    )
    _blob_cache[local_sha] = res["sha"]
    return res["sha"]


def commit_meta(repo: str, commit: str) -> tuple[list[str], str]:
    """返回 ([作者名, 邮箱, 时间, 提交者名, 邮箱, 时间], 原始提交正文)。"""
    meta = git(
        "-C", repo, "log", "-1", "--format=%an%x00%ae%x00%aI%x00%cn%x00%ce%x00%cI", commit
    ).split("\0")
    raw = subprocess.run(
        ["git", "-C", repo, "cat-file", "commit", commit], capture_output=True, check=True
    ).stdout
    # 正文必须原样取出：rstrip 掉末尾换行会让生成的 commit 对象与本地不同，SHA 就对不上
    message = raw.split(b"\n\n", 1)[1].decode("utf-8")
    return meta, message


def replay(repo: str, slug: str, base: str, head: str, dry_run: bool) -> str:
    commits = git("-C", repo, "rev-list", "--reverse", f"{base}..{head}").split()
    if not commits:
        print("没有需要推送的提交，远端已是最新。")
        return base
    print(f"基线 {base[:9]} → 待推 {len(commits)} 个提交")
    if dry_run:
        for c in commits:
            print("  " + git("-C", repo, "log", "-1", "--format=%h %s", c).strip())
        return base

    parent = base
    for idx, c in enumerate(commits, 1):
        subject = git("-C", repo, "log", "-1", "--format=%s", c).strip()
        print(f"[{idx}/{len(commits)}] {c[:9]} {subject}")

        entries = tree_entries(c)
        tree: list[dict] = []
        for status, old_path, new_path in changed(c):
            if status[:1] == "D":
                tree.append({"path": old_path, "mode": "100644", "type": "blob", "sha": None})
                continue
            if status[:1] in ("R", "C") and old_path != new_path:
                tree.append({"path": old_path, "mode": "100644", "type": "blob", "sha": None})
            mode, blob = entries[new_path]
            tree.append(
                {"path": new_path, "mode": mode, "type": "blob", "sha": upload_blob(repo, slug, blob)}
            )

        base_tree = api("GET", f"/repos/{slug}/git/commits/{parent}")["tree"]["sha"]
        new_tree = api("POST", f"/repos/{slug}/git/trees", {"base_tree": base_tree, "tree": tree})

        meta, message = commit_meta(repo, c)
        new_commit = api(
            "POST",
            f"/repos/{slug}/git/commits",
            {
                "message": message,
                "tree": new_tree["sha"],
                "parents": [parent],
                "author": {"name": meta[0], "email": meta[1], "date": meta[2]},
                "committer": {"name": meta[3], "email": meta[4], "date": meta[5]},
            },
        )
        parent = new_commit["sha"]
        same = "" if parent == c else "  (SHA 与本地不同)"
        print(f"    -> {parent[:9]}{same}  变更 {len(tree)} 项")
    return parent


def push_tag(repo: str, slug: str, name: str, target: str) -> None:
    raw = subprocess.run(
        ["git", "-C", repo, "cat-file", "tag", name], capture_output=True
    )
    if raw.returncode != 0:  # 轻量标签：直接指向提交
        api("POST", f"/repos/{slug}/git/refs", {"ref": f"refs/tags/{name}", "sha": target})
        print(f"标签 {name}（轻量）-> {target[:9]}")
        return
    text = raw.stdout.decode()
    header, message = text.split("\n\n", 1)
    fields = dict(line.split(" ", 1) for line in header.splitlines())
    tagger = fields.get("tagger", "")
    m = re.match(r"(.+) <(.+)> (\d+) ([+-]\d{4})$", tagger)
    if not m:
        raise PushError(f"标签 {name} 的 tagger 行无法解析：{tagger}")
    import datetime

    offset = datetime.timezone(datetime.timedelta(hours=int(m.group(4)[:3])))
    date = datetime.datetime.fromtimestamp(int(m.group(3)), offset).isoformat()
    obj = api(
        "POST",
        f"/repos/{slug}/git/tags",
        {
            "tag": name,
            "message": message,
            "object": fields["object"],
            "type": fields["type"],
            "tagger": {"name": m.group(1), "email": m.group(2), "date": date},
        },
    )
    api("POST", f"/repos/{slug}/git/refs", {"ref": f"refs/tags/{name}", "sha": obj["sha"]})
    print(f"标签 {name}（annotated）-> {obj['sha'][:9]}")


# --------------------------------------------------------------------------- main


def main() -> int:
    parser = argparse.ArgumentParser(description="用 GitHub Git Data API 推送提交（github.com 不通时的替代方案）")
    parser.add_argument("--repo", help="仓库工作目录，默认当前目录所在的 git 仓库")
    parser.add_argument("--slug", help="owner/repo，默认从 origin 解析")
    parser.add_argument("--branch", default="master", help="目标分支，默认 master")
    parser.add_argument("--base", help="起始提交，默认取远端该分支当前头")
    parser.add_argument("--tag", action="append", default=[], help="顺带推送的本地标签，可重复")
    parser.add_argument("--dry-run", action="store_true", help="只列出提交，不发任何请求")
    args = parser.parse_args()

    repo = os.path.abspath(args.repo) if args.repo else repo_dir()
    slug = args.slug or remote_slug(repo)
    head = git("-C", repo, "rev-parse", "HEAD").strip()
    print(f"仓库 {slug}  分支 {args.branch}  本地 HEAD {head[:9]}")

    if args.base:
        base = git("-C", repo, "rev-parse", args.base).strip()
    else:
        remote_head = api("GET", f"/repos/{slug}/git/ref/heads/{args.branch}")["object"]["sha"]
        base = git("-C", repo, "rev-parse", remote_head, check=False).strip()
        if not base:
            raise PushError(
                f"远端头 {remote_head[:9]} 在本地不存在——远端有你没有的提交，"
                f"请先 git fetch 并合并（本脚本不做 merge）"
            )
        print(f"远端 {args.branch} 当前头 {remote_head[:9]}")

    if subprocess.run(
        ["git", "-C", repo, "merge-base", "--is-ancestor", base, head]
    ).returncode != 0:
        raise PushError(f"{base[:9]} 不是 HEAD 的祖先，无法快进；请先同步远端历史")

    new_head = replay(repo, slug, base, head, args.dry_run)
    if args.dry_run or new_head == base:
        return 0

    local_tree = git("-C", repo, "rev-parse", "HEAD^{tree}").strip()
    remote_tree = api("GET", f"/repos/{slug}/git/commits/{new_head}")["tree"]["sha"]
    if local_tree != remote_tree:
        raise PushError(f"树不一致（本地 {local_tree} / 远端 {remote_tree}），拒绝更新分支引用")
    print(f"树校验一致 {local_tree}")

    api("PATCH", f"/repos/{slug}/git/refs/heads/{args.branch}", {"sha": new_head, "force": False})
    # 同步本地跟踪引用，免得 git status 一直显示 "ahead N"
    subprocess.run(["git", "-C", repo, "update-ref", f"refs/remotes/origin/{args.branch}", new_head])
    print(f"{args.branch} 已更新 -> {new_head}")
    print(f"与本地 HEAD 完全一致：{new_head == head}")

    for tag in args.tag:
        push_tag(repo, slug, tag, new_head)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except PushError as exc:
        print(f"\n失败：{exc}", file=sys.stderr)
        sys.exit(1)
