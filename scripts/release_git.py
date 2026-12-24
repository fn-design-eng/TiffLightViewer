"""Read-only Git checks used by the release preflight."""

from __future__ import annotations

import os
from pathlib import Path
import re
import subprocess
from typing import Protocol


_PUBLIC_NAMES = {"fn-design-eng", "fndesign"}
_IDENTITY_RE = re.compile(rb"^(.*?) <([^<>]+)> [0-9]+ [+-][0-9]{4}$")


class _Scanner(Protocol):
    email: str

    def check(self, label: str, data: bytes) -> None: ...

    def issue(self, label: str, category: str) -> None: ...


def _git(root: Path, *args: str) -> bytes:
    env = os.environ.copy()
    env["GIT_OPTIONAL_LOCKS"] = "0"
    env["GIT_TERMINAL_PROMPT"] = "0"
    env["GIT_NO_REPLACE_OBJECTS"] = "1"
    result = subprocess.run(
        ["git", "-C", str(root), *args],
        stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL,
        env=env,
        check=False,
    )
    if result.returncode:
        raise RuntimeError("Gitの読み取りに失敗しました。")
    return result.stdout


def _check_identity(scanner: _Scanner, label: str, identity: bytes) -> None:
    scanner.check(label, identity)
    match = _IDENTITY_RE.fullmatch(identity.strip())
    if not match:
        scanner.issue(label, "git_identity")
        return

    name = match.group(1).decode("utf-8", "replace").casefold()
    email = match.group(2).decode("utf-8", "replace").casefold()
    if name not in _PUBLIC_NAMES or email != scanner.email.casefold():
        scanner.issue(label, "git_identity")


def _selected_refs(root: Path, refs: list[str]) -> list[tuple[str, bytes]]:
    selectors = list(refs)
    if not selectors:
        raw = _git(
            root,
            "for-each-ref",
            "--format=%(refname)%00%(objectname)",
            "refs/heads",
            "refs/tags",
        )
        for line in raw.splitlines():
            name, separator, object_id = line.partition(b"\0")
            if separator and name and object_id:
                selectors.append(name.decode("utf-8", "surrogateescape"))
        selectors.append("HEAD")

    selected: list[tuple[str, bytes]] = []
    for selector in selectors:
        resolved = _git(
            root,
            "rev-parse",
            "--verify",
            "--end-of-options",
            f"{selector}^{{object}}",
        ).strip()
        if not re.fullmatch(rb"[0-9a-fA-F]{40,64}", resolved):
            raise RuntimeError("Git参照を安全に解決できませんでした。")
        selected.append((selector, resolved))
    if not selected:
        raise RuntimeError("検査対象のGit参照がありません。")
    return selected


def check_git(root: Path, scanner: _Scanner, refs: list[str], identity_only: bool) -> None:
    """Scan Git identities, selected refs, reachable history, trees, and blobs."""
    for label, variable in (
        ("git-author-config", "GIT_AUTHOR_IDENT"),
        ("git-committer-config", "GIT_COMMITTER_IDENT"),
    ):
        _check_identity(scanner, label, _git(root, "var", variable).strip())
    if identity_only:
        return
    if _git(root, "rev-parse", "--is-shallow-repository").strip() != b"false":
        raise RuntimeError("浅いGitクローンでは履歴全体を検査できません。")

    selected = _selected_refs(root, refs)
    revision_args: list[str] = []
    for index, (selector, object_id) in enumerate(selected, start=1):
        scanner.check(f"git-ref-name-{index}", selector.encode("utf-8", "surrogateescape"))
        scanner.check(f"git-ref-object-{index}", object_id)
        revision_args.append(object_id.decode("ascii"))

    commit_ids = _git(root, "rev-list", *revision_args).splitlines()
    if not commit_ids:
        raise RuntimeError("公開参照からコミットを取得できませんでした。")

    object_paths: dict[bytes, set[bytes]] = {}
    blob_ids: set[bytes] = set()
    for index, commit_id in enumerate(commit_ids, start=1):
        commit = _git(root, "cat-file", "commit", commit_id.decode("ascii"))
        header, separator, message = commit.partition(b"\n\n")
        if not separator:
            raise RuntimeError("Gitコミットを読み取れませんでした。")
        for line in header.splitlines():
            if line.startswith(b"author "):
                _check_identity(scanner, f"git-author-{index}", line[7:])
            elif line.startswith(b"committer "):
                _check_identity(scanner, f"git-committer-{index}", line[10:])
        scanner.check(f"git-message-{index}", message)

        tree = _git(root, "ls-tree", "--full-tree", "-r", "-z", commit_id.decode("ascii"))
        for entry in tree.split(b"\0"):
            if not entry:
                continue
            metadata, separator, path = entry.partition(b"\t")
            if not separator:
                raise RuntimeError("Gitツリーを読み取れませんでした。")
            fields = metadata.split()
            if len(fields) != 3:
                raise RuntimeError("Gitツリーの形式が不正です。")
            object_id = fields[2]
            object_paths.setdefault(object_id, set()).add(path)
            if fields[1] == b"blob":
                blob_ids.add(object_id)

    seen_tag_objects: set[bytes] = set()
    for index, (_, object_id) in enumerate(selected, start=1):
        current = object_id
        tag_index = 0
        while _git(root, "cat-file", "-t", current.decode("ascii")).strip() == b"tag":
            if current in seen_tag_objects:
                break
            seen_tag_objects.add(current)
            tag_index += 1
            tag = _git(root, "cat-file", "tag", current.decode("ascii"))
            header, separator, message = tag.partition(b"\n\n")
            if not separator:
                raise RuntimeError("Gitタグを読み取れませんでした。")
            for line in header.splitlines():
                if line.startswith(b"tagger "):
                    _check_identity(scanner, f"git-tagger-{index}-{tag_index}", line[7:])
                elif line.startswith(b"tag "):
                    scanner.check(f"git-tag-name-{index}-{tag_index}", line[4:])
            scanner.check(f"git-tag-message-{index}-{tag_index}", message)
            target = next(
                (line[7:] for line in header.splitlines() if line.startswith(b"object ")),
                b"",
            )
            if not re.fullmatch(rb"[0-9a-fA-F]{40,64}", target):
                raise RuntimeError("Gitタグの対象を解決できませんでした。")
            scanner.check(f"git-tag-target-{index}-{tag_index}", target)
            current = target

    scanned_blobs = 0
    counter = 0
    for object_id, paths in object_paths.items():
        for path in sorted(paths):
            counter += 1
            scanner.check(f"git-file-name-{counter}", path)
            if path.rsplit(b"/", 1)[-1].lower().startswith(b".env"):
                scanner.issue(f"git-file-name-{counter}", "dotenv")
        if object_id not in blob_ids:
            continue
        data = _git(root, "cat-file", "blob", object_id.decode("ascii"))
        scanned_blobs += 1
        label = (
            f"git-image-{scanned_blobs}"
            if data.startswith((b"\x89PNG\r\n\x1a\n", b"\0\0\x01\0"))
            else f"git-file-content-{scanned_blobs}"
        )
        scanner.check(label, data)
