#!/usr/bin/env python3
"""墨子知识层自检入口：随知识层发布，目标项目跑同一条命令自查。

只依赖标准库，只判断随知识层发布到目标项目的那部分内容。发布面留在墨子仓库，
不在这里判断：目标项目里同名的 `manifest.json` 或 `skills/` 归目标项目自己，
本脚本没有管辖权，判它们只会对目标项目产生误报。

检查项（可用位置参数只跑其中一项）：

  links      知识层 Markdown 的相对链接的目标存在
  knowledge 正文不出现本仓库不存在的机制（悬空契约的黑名单），也不出现只在墨子仓库成立
            的路径（`tests/`、`mozi.py`）——目标项目跑不动那些命令；`seed:cut` 标记块内的
            上游专有内容不算在内（`copy` 发布时会把它们剪掉），标记不配对则报错
  notes     Agent Note 的路径、状态、固定章节与取代标记
  notes-candidates  列出 Agent Note 归档候选（满 60 天、30 天未动、无入站链接；不自动处置）
  lessons   `local/LESSONS.md` 的条目格式、来源与执行者闭集、活跃条数与单条长度

退出码：0 全部通过，1 存在违规，2 用法错误。
"""

from __future__ import annotations

import argparse
import re
import sys
from datetime import date
from pathlib import Path

# 项目根 = 本文件上溯三层（docs/mozi/scripts/check.py）
DEFAULT_ROOT = Path(__file__).resolve().parents[3]

# 本脚本的管辖范围：只有随知识层发布的这棵树。
# 目标项目里同名的 manifest.json / skills/ 归目标项目自己，不在管辖范围内。
KNOWLEDGE_DIR = "docs/mozi"

LIFECYCLES = ("proposed", "implemented", "rejected", "archived")
CLASSES = ("feature", "bug-fix", "simplification", "architecture", "process", "testing")

# 固定章节：生命周期 -> 必需章节
REQUIRED_SECTIONS = {
    "proposed": ("## 问题", "## 提案", "## 曾考虑的替代方案", "## 验收标准", "## 风险"),
    "implemented": ("## 问题", "## 决策", "## 曾考虑的替代方案", "## 后果"),
    "rejected": ("## 问题", "## 提案", "## 曾考虑的替代方案"),
    "archived": ("## 问题", "## 决策", "## 曾考虑的替代方案", "## 后果"),
}

# implemented/archived 不得出现的提案期标题
PROPOSAL_HEADINGS = ("## 提案", "## 计划", "## 迁移计划", "## 验收标准")

# 本仓库不存在的机制，正文一旦提到就是悬空契约。
# `.mozi/` 曾经也是黑名单项；manifest 的 `directories` 让它成为真实发布的目录（artifacts、
# handoff），于是从黑名单里移出，改由「清单声明即机制存在」来判定。
FORBIDDEN_LITERALS = ("decisions.tsv",)

# 只在墨子仓库成立的路径：随知识层发布后目标项目跑不动，写进正文就是误导
REPO_ONLY_LITERALS = ("tests/", "mozi.py")

# seeded 条目里上游专有的片段用这对标记包住；`copy` 发布时剪掉，标记块内的路径不算误导
SEED_OPEN = "<!-- seed:cut -->"
SEED_CLOSE = "<!-- /seed:cut -->"

SKIP_DIRS = {".git", "node_modules", "__pycache__"}
CJK = re.compile(r"[\u4e00-\u9fff]")
LINK = re.compile(r"\[([^\]]*)\]\(([^)]+)\)")
NOTE_NAME = re.compile(r"^(\d{4})-(\d{2})-(\d{2})-[a-z0-9][a-z0-9-]*\.md$")
STATUS_LINE = re.compile(r"^Status: (proposed|implemented|rejected)( — .+)?$")
ARCHIVED_LINE = re.compile(r"^Archived: (\d{4})-(\d{2})-(\d{2})$")

# 目标项目自己的教训台账：格式与容量写在这里的文档里，由本脚本执行。
LESSONS_PATH = "docs/mozi/local/LESSONS.md"
LESSON_ENTRY = re.compile(
    r"^- \[(\d{4})-(\d{2})-(\d{2})｜([^｜]+?)\] \*\*(.+?)\*\* (.+?) -> (.+?) ｜ 执行者: ([^｜]+)$"
)
LESSON_SOURCES = ("用户纠正", "命令失败", "缺陷", "更优做法", "用户偏好")
LESSON_EXECUTORS = ("check", "test", "type", "doc", "无")
LESSONS_MAX_ENTRIES = 15
LESSON_MAX_CHARS = 200


class Report:
    def __init__(self) -> None:
        self.failures: list[tuple[str, str]] = []
        self.passes = 0

    def fail(self, check: str, message: str) -> None:
        self.failures.append((check, message))

    def ok(self, check: str, count: int) -> None:
        self.passes += count

    def emit(self) -> int:
        for check, message in self.failures:
            print(f"FAIL [{check}] {message}")
        if self.failures:
            print(f"check: {len(self.failures)} 项违规（通过 {self.passes} 项）")
            return 1
        print(f"check: 全部通过（{self.passes} 项）")
        return 0


def markdown_files(knowledge_dir: Path) -> list[Path]:
    files: list[Path] = []
    for path in knowledge_dir.rglob("*.md"):
        if SKIP_DIRS.intersection(path.parts):
            continue
        files.append(path)
    return sorted(files)


def is_placeholder(target: str) -> bool:
    """文档里的模板占位（`<相对链接>`、`2026-…-….md`）不是链接缺陷。"""
    return "<" in target or "…" in target


def relative(path: Path, root: Path) -> str:
    return path.relative_to(root).as_posix()


def iter_markdown_lines(text: str):
    """产出 (行号, 行, 是否在代码块内)，避免把示例当作正文规则。"""
    in_code = False
    for line_no, line in enumerate(text.splitlines(), 1):
        if line.strip().startswith("```"):
            in_code = not in_code
            yield line_no, line, True
            continue
        yield line_no, line, in_code


def link_failures(paths: list[Path], root: Path) -> list[str]:
    """一组 Markdown 的相对链接缺陷；给自检器和仓库侧的发布面测试共用。"""
    failures: list[str] = []
    for path in paths:
        text = path.read_text(encoding="utf-8")
        for line_no, line, in_code in iter_markdown_lines(text):
            if in_code:
                continue
            for match in LINK.finditer(line):
                target = match.group(2).strip()
                if not target or target.startswith(("http://", "https://", "#", "mailto:")):
                    continue
                if is_placeholder(target):
                    continue
                target = target.split("#", 1)[0]
                if not target:
                    continue
                if not (path.parent / target).exists():
                    failures.append(f"{relative(path, root)}:{line_no} -> {match.group(2)}")
    return failures


def check_links(root: Path, report: Report) -> None:
    knowledge_dir = root / KNOWLEDGE_DIR
    if not knowledge_dir.is_dir():
        return  # 目标项目可能还没有知识层
    paths = markdown_files(knowledge_dir)
    for message in link_failures(paths, root):
        report.fail("links", message)
    report.ok("links", len(paths))


def published_lines(text: str) -> tuple[list[tuple[int, str]], list[str]]:
    """按发布时真实形态拆行：seed:cut 块会被 `copy` 剪掉，不算发布出去的正文。

    返回 (会发布出去的行, 标记缺陷)。标记不配对时报缺陷而不是静默按单边处理。
    """
    visible: list[tuple[int, str]] = []
    problems: list[str] = []
    inside = False
    for line_no, line in enumerate(text.splitlines(), 1):
        stripped = line.strip()
        if stripped == SEED_OPEN:
            if inside:
                problems.append(f"第 {line_no} 行 seed:cut 开始标记重复，块不能嵌套")
            inside = True
            continue
        if stripped == SEED_CLOSE:
            if not inside:
                problems.append(f"第 {line_no} 行 seed:cut 结束标记没有对应的开始")
            inside = False
            continue
        if not inside:
            visible.append((line_no, line))
    if inside:
        problems.append("seed:cut 开始标记没有闭合")
    return visible, problems


def check_knowledge(root: Path, report: Report) -> None:
    knowledge_dir = root / KNOWLEDGE_DIR
    if not knowledge_dir.is_dir():
        return  # 目标项目可能还没有知识层
    notes_dir = knowledge_dir / "agent-notes"
    for path in markdown_files(knowledge_dir):
        # Agent Note 是历史记录：它必须能点名被移除的机制，否则「为什么删」无法查。
        if path.is_relative_to(notes_dir):
            continue
        report.ok("knowledge", 1)
        rel = relative(path, root)
        lines, problems = published_lines(path.read_text(encoding="utf-8"))
        for problem in problems:
            report.fail("knowledge", f"{rel} {problem}")
        in_code = False
        for line_no, line in lines:
            if line.strip().startswith("```"):
                in_code = not in_code
                continue
            if in_code:
                continue
            for literal in FORBIDDEN_LITERALS:
                if literal in line:
                    report.fail(
                        "knowledge",
                        f"{rel}:{line_no} 提到本仓库不存在的机制：{literal}",
                    )
            for literal in REPO_ONLY_LITERALS:
                if literal in line:
                    report.fail(
                        "knowledge",
                        f"{rel}:{line_no} 正文提到只在墨子仓库成立的路径：{literal}",
                    )


def note_records(notes_dir: Path) -> list[tuple[Path, tuple[str, ...]]]:
    """列出 Agent Note 记录（跳过目录说明文件）。"""
    records: list[tuple[Path, tuple[str, ...]]] = []
    for path in sorted(notes_dir.rglob("*.md")):
        if path.name == "AGENTS.md":
            continue
        parts = path.relative_to(notes_dir).parts
        if len(parts) == 1:
            continue  # 目录说明（README.md）不是记录
        records.append((path, parts))
    return records


def marker_targets(line: str) -> list[str]:
    bare = line.strip().lstrip(">").strip().lstrip("-").strip().strip("*").strip()
    if not (bare.startswith("取代：") or bare.startswith("被取代：")):
        return []
    return [target.strip() for _, target in LINK.findall(line)]


def check_notes(root: Path, report: Report) -> None:
    notes_dir = root / "docs/mozi/agent-notes"
    if not notes_dir.is_dir():
        return
    for path, parts in note_records(notes_dir):
        rel = relative(path, root)
        if len(parts) != 3:
            report.fail("notes", f"{rel} 路径必须是 {{lifecycle}}/{{class}}/{{date}}-{{slug}}.md")
            continue
        lifecycle, category, _ = parts
        if lifecycle not in LIFECYCLES:
            report.fail("notes", f"{rel} 生命周期 {lifecycle!r} 不在闭集内")
            continue
        if category not in CLASSES:
            report.fail("notes", f"{rel} 类别 {category!r} 不在闭集内")
        match = NOTE_NAME.match(path.name)
        if not match:
            report.fail("notes", f"{rel} 文件名不是 yyyy-mm-dd-slug.md")
            continue
        try:
            date(int(match.group(1)), int(match.group(2)), int(match.group(3)))
        except ValueError:
            report.fail("notes", f"{rel} 文件名日期不合法")
            continue
        check_note_body(path, rel, lifecycle, report)


def check_note_body(path: Path, rel: str, lifecycle: str, report: Report) -> None:
    lines = path.read_text(encoding="utf-8").splitlines()
    if len(lines) < 3:
        report.fail("notes", f"{rel} 过短，缺少头部块")
        return
    title = lines[0]
    if not title.startswith("# Agent Note: ") or not CJK.search(title):
        report.fail("notes", f"{rel} 首行必须是含中文的 `# Agent Note: <标题>`")
    if lines[1].strip():
        report.fail("notes", f"{rel} 标题与 Status 行之间必须是空行")
    status = STATUS_LINE.match(lines[2].strip())
    if not status:
        report.fail("notes", f"{rel} 第 3 行必须是 `Status: proposed|implemented|rejected — 原因`")
        return
    value, reason = status.group(1), status.group(2)
    if lifecycle == "archived":
        if value != "implemented":
            report.fail("notes", f"{rel} 归档记录的状态必须是 implemented")
        if len(lines) < 4:
            report.fail("notes", f"{rel} 归档记录缺少 Archived 行")
        else:
            archived = ARCHIVED_LINE.match(lines[3].strip())
            if not archived:
                report.fail("notes", f"{rel} 归档记录第 4 行必须是 `Archived: YYYY-MM-DD`")
            else:
                try:
                    stamp = date(*(int(archived.group(i)) for i in (1, 2, 3)))
                except ValueError:
                    report.fail("notes", f"{rel} Archived 日期不合法")
                    stamp = None
                if stamp and stamp > date.today():
                    report.fail("notes", f"{rel} Archived 日期不得晚于今天")
    elif value != lifecycle:
        report.fail("notes", f"{rel} Status: {value} 与所在目录 {lifecycle} 不一致")
    if value == "rejected" and not (reason and CJK.search(reason)):
        report.fail("notes", f"{rel} rejected 记录必须带中文拒绝原因")

    headings = [line.strip() for line in lines if line.startswith("## ")]
    if not headings or headings[0] != "## 问题":
        report.fail("notes", f"{rel} 正文必须以 `## 问题` 开头")
    for section in REQUIRED_SECTIONS[lifecycle]:
        if section not in headings:
            report.fail("notes", f"{rel} 缺少固定章节 {section}")
    if lifecycle in ("implemented", "archived"):
        for heading in PROPOSAL_HEADINGS:
            if heading in headings:
                report.fail("notes", f"{rel} 不得包含提案期标题 {heading}")
    body = "\n".join(lines[3:])
    if not CJK.search(body):
        report.fail("notes", f"{rel} 正文必须使用中文")
    check_supersede_markers(path, lines, rel, report)
    report.ok("notes", 1)


def check_supersede_markers(path: Path, lines: list[str], rel: str, report: Report) -> None:
    for line_no, line in enumerate(lines, 1):
        if not marker_targets(line):
            continue
        links = LINK.findall(line)
        if len(links) != 1:
            report.fail("notes", f"{rel}:{line_no} 取代标记必须恰好包含一个相对链接")
            continue
        target = links[0][1].strip()
        if is_placeholder(target) or target.startswith(("http://", "https://")) or target.startswith("#"):
            report.fail("notes", f"{rel}:{line_no} 取代标记必须指向一份活跃 Agent Note 的相对链接")
        elif not (path.parent / target.split("#", 1)[0]).exists():
            report.fail("notes", f"{rel}:{line_no} 取代标记指向的记录不存在：{target}")
        if not CJK.search(line):
            report.fail("notes", f"{rel}:{line_no} 取代标记的范围说明必须含中文")


def check_lessons(root: Path, report: Report) -> None:
    """`local/LESSONS.md` 的条目形态与容量。

    只判「看起来是条目」的行（`- [` 开头）：说明性列表不参与，免得把散文判成格式错误。
    `seed:cut` 块内的上游条目按发布形态忽略。格式、来源与执行者取值、条数与长度
    都写在 LESSONS.md 自己里，这里只是它的执行者。
    """
    path = root / LESSONS_PATH
    if not path.is_file():
        return  # 目标项目可能还没接入知识层
    report.ok("lessons", 1)
    lines, problems = published_lines(path.read_text(encoding="utf-8"))
    for problem in problems:
        report.fail("lessons", f"{LESSONS_PATH} {problem}")
    entries = 0
    in_code = False
    for line_no, line in lines:
        stripped = line.strip()
        if stripped.startswith("```"):
            in_code = not in_code
            continue
        if in_code or not stripped.startswith("- ["):
            continue
        entries += 1
        where = f"{LESSONS_PATH}:{line_no}"
        match = LESSON_ENTRY.match(stripped)
        if not match:
            report.fail(
                "lessons",
                f"{where} 条目不符合格式："
                "- [YYYY-MM-DD｜来源] **标题：** 现象 -> 做法 ｜ 执行者: <check|test|type|doc|无>",
            )
            continue
        year, month, day, source = match.group(1), match.group(2), match.group(3), match.group(4)
        try:
            date(int(year), int(month), int(day))
        except ValueError:
            report.fail("lessons", f"{where} 日期 {year}-{month}-{day} 不是合法日期")
        if source not in LESSON_SOURCES:
            report.fail("lessons", f"{where} 来源 '{source}' 不在闭集内：{'、'.join(LESSON_SOURCES)}")
        executor = match.group(8)
        if executor not in LESSON_EXECUTORS:
            report.fail(
                "lessons",
                f"{where} 执行者 '{executor}' 不在闭集内：{'、'.join(LESSON_EXECUTORS)}",
            )
        if len(stripped) > LESSON_MAX_CHARS:
            report.fail("lessons", f"{where} 条目 {len(stripped)} 字，超过 {LESSON_MAX_CHARS}")
    if entries > LESSONS_MAX_ENTRIES:
        report.fail(
            "lessons",
            f"{LESSONS_PATH} 活跃条目 {entries} 条，超过 {LESSONS_MAX_ENTRIES}；先合并相近条目",
        )
    report.ok("lessons", entries)


def note_candidates(root: Path) -> list[str]:
    """列出 Agent Note 归档候选，不自动处置。

    归档是人的决定（README 明示），本命令只把「可能过时」的候选举出来给人审：
    创建满 60 天、近 30 天未被修改、且没有任何活跃记录或文档入站链接指向它。
    入站链接是「仍被当权威引用」的信号；无入站 + 久未动 = 该人工看一眼是否归档。
    """
    notes_dir = root / "docs/mozi/agent-notes"
    if not notes_dir.is_dir():
        return []
    candidates: list[str] = []
    active = [path for path, _ in note_records(notes_dir) if path.parts[-3] == "implemented"]
    all_md = markdown_files(root / "docs/mozi")
    for path in active:
        rel = path.relative_to(root / "docs/mozi").as_posix()
        m = NOTE_NAME.match(path.name)
        if not m:
            continue
        try:
            created = date(int(m.group(1)), int(m.group(2)), int(m.group(3)))
        except ValueError:
            continue
        if (date.today() - created).days < 60:
            continue
        import os as _os
        try:
            mtime = date.fromtimestamp(path.stat().st_mtime)
        except OSError:
            continue
        if (date.today() - mtime).days < 30:
            continue
        linked = any(
            rel in text or path.name in text
            for p in all_md
            if p != path
            for text in [p.read_text(encoding="utf-8", errors="ignore")]
        )
        if not linked:
            candidates.append(rel)
    return candidates


def check_note_candidates(root: Path, report: Report) -> None:
    candidates = note_candidates(root)
    if candidates:
        for rel in candidates:
            print(f"CANDIDATE {rel}（满 60 天、30 天未动、无入站链接；归档与否由人决定）")
        report.ok("notes-candidates", len(candidates))
    else:
        report.ok("notes-candidates", 0)


CHECKS = {
    "links": check_links,
    "knowledge": check_knowledge,
    "notes": check_notes,
    "notes-candidates": check_note_candidates,
    "lessons": check_lessons,
}


def main() -> int:
    parser = argparse.ArgumentParser(
        description="墨子知识层自检入口（只判随知识层发布的 docs/mozi/）",
        epilog="示例：python3 docs/mozi/scripts/check.py    （只跑一项：check.py notes）",
    )
    parser.add_argument(
        "only",
        nargs="?",
        choices=sorted(CHECKS),
        help="只运行指定检查；省略时全部运行",
    )
    parser.add_argument("--project-root", default=str(DEFAULT_ROOT), help="项目根目录（默认本文件上溯三层）")
    args = parser.parse_args()

    root = Path(args.project_root).expanduser().resolve()
    if not root.is_dir():
        print(f"error: 项目根不存在：{root}", file=sys.stderr)
        return 2
    report = Report()
    for name, check in CHECKS.items():
        if args.only and args.only != name:
            continue
        check(root, report)
    return report.emit()


if __name__ == "__main__":
    raise SystemExit(main())
