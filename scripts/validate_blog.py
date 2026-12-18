#!/usr/bin/env python3
"""Validate Delta System blog metadata, links, code references, and prohibited terms."""

from __future__ import annotations

import datetime
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
BLOG = ROOT / "docs" / "blog-series"
TEMPLATE_DIR = BLOG / "_templates"

REQUIRED_FIELDS = [
    "title",
    "series",
    "part",
    "level",
    "status",
    "last_verified",
    "dotnet_sdk",
    "canonical_for",
    "prerequisites",
    "code_refs",
    "tests",
    "evidence_commands",
    "devto_tags",
]

ALLOWED_LEVELS = {"beginner", "intermediate", "advanced", "staff"}
ALLOWED_STATUSES = {"draft", "review", "published", "planned"}
TAG_RE = re.compile(r"^[a-z0-9]+$")
SERIES_PART_RE = re.compile(r"^part-\d{2,}-.+\.md$")
LINK_RE = re.compile(r"!?\[[^\]]*\]\(([^)\s]+)(?:\s+\"[^\"]*\")?\)")
FORBIDDEN_PATTERNS = [
    (re.compile(r"\bariel\b", re.IGNORECASE), "reference to another project"),
    (re.compile(r"\bjava\b", re.IGNORECASE), "reference to Java runtime"),
    (re.compile(r"\bspring boot\b", re.IGNORECASE), "reference to Spring Boot"),
    (re.compile(r"\bspring framework\b", re.IGNORECASE), "reference to Spring Framework"),
    (re.compile(r"\bgradle\b", re.IGNORECASE), "reference to Gradle"),
    (re.compile(r"\bclone\b", re.IGNORECASE), "clone framing"),
]


def parse_scalar(value: str):
    value = value.strip()
    if value.startswith("[") and value.endswith("]"):
        inner = value[1:-1].strip()
        if not inner:
            return []
        items = []
        current = ""
        in_quotes = False
        for char in inner:
            if char == '"':
                in_quotes = not in_quotes
                continue
            if char == "," and not in_quotes:
                items.append(current.strip())
                current = ""
                continue
            current += char
        if current.strip():
            items.append(current.strip())
        return items
    if (value.startswith('"') and value.endswith('"')) or (value.startswith("'") and value.endswith("'")):
        return value[1:-1]
    if re.fullmatch(r"-?\d+", value):
        return int(value)
    return value


def parse_frontmatter(text: str):
    if not text.startswith("---\n"):
        return None, text
    end = text.find("\n---\n", 4)
    if end == -1:
        return None, text
    block = text[4:end]
    data = {}
    for line in block.splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if ":" not in line:
            raise ValueError(f"Invalid frontmatter line: {line!r}")
        key, raw_value = line.split(":", 1)
        data[key.strip()] = parse_scalar(raw_value)
    return data, text[end + 5 :]


def validate_links(path: Path, errors: list[str]) -> None:
    text = path.read_text(encoding="utf-8")
    for match in LINK_RE.finditer(text):
        target = match.group(1).strip()
        if target.startswith(("http://", "https://", "mailto:", "tel:", "#")):
            continue
        if target.startswith("{"):
            continue
        target_path = target.split("#", 1)[0]
        if not target_path:
            continue
        resolved = (path.parent / target_path).resolve()
        if not resolved.exists():
            errors.append(f"{path.relative_to(ROOT)}: broken link '{target}'")


def validate_forbidden_terms(path: Path, errors: list[str]) -> None:
    text = path.read_text(encoding="utf-8")
    for pattern, reason in FORBIDDEN_PATTERNS:
        if pattern.search(text):
            errors.append(f"{path.relative_to(ROOT)}: contains {reason} ({pattern.pattern})")


def main() -> int:
    errors: list[str] = []
    warnings: list[str] = []
    seen_series_parts: dict[tuple[str, int], Path] = {}
    article_count = 0

    if not BLOG.exists():
        print("Blog directory not found", file=sys.stderr)
        return 1

    md_files = sorted(BLOG.rglob("*.md"))
    for path in md_files:
        if TEMPLATE_DIR in path.parents:
            continue
        validate_links(path, errors)
        if path.name not in {"style-guide.md", "glossary.md"}:
            validate_forbidden_terms(path, errors)

    for path in md_files:
        if TEMPLATE_DIR in path.parents:
            continue
        if not SERIES_PART_RE.match(path.name):
            continue
        article_count += 1
        rel = path.relative_to(ROOT)
        data, _body = parse_frontmatter(path.read_text(encoding="utf-8"))
        if data is None:
            errors.append(f"{rel}: missing YAML frontmatter")
            continue

        for field in REQUIRED_FIELDS:
            if field not in data:
                errors.append(f"{rel}: missing frontmatter field '{field}'")

        series = str(data.get("series", ""))
        if series and path.parent.name != series:
            errors.append(f"{rel}: series '{series}' does not match directory '{path.parent.name}'")

        part = data.get("part")
        if not isinstance(part, int) or part < 1:
            errors.append(f"{rel}: part must be a positive integer")
        else:
            key = (series, part)
            if key in seen_series_parts:
                errors.append(f"{rel}: duplicate series/part {key} also used by {seen_series_parts[key].relative_to(ROOT)}")
            seen_series_parts[key] = path

        if data.get("level") not in ALLOWED_LEVELS:
            errors.append(f"{rel}: invalid level '{data.get('level')}'")
        if data.get("status") not in ALLOWED_STATUSES:
            errors.append(f"{rel}: invalid status '{data.get('status')}'")

        last_verified = str(data.get("last_verified", ""))
        try:
            datetime.date.fromisoformat(last_verified)
        except ValueError:
            errors.append(f"{rel}: last_verified must be YYYY-MM-DD, got '{last_verified}'")

        tags = data.get("devto_tags")
        if not isinstance(tags, list) or len(tags) != 4:
            errors.append(f"{rel}: devto_tags must contain exactly four tags")
        elif any(not TAG_RE.match(str(tag)) for tag in tags):
            errors.append(f"{rel}: devto_tags must be lowercase alphanumeric")

        for field in ("code_refs", "tests"):
            refs = data.get(field)
            if not isinstance(refs, list) or not refs:
                errors.append(f"{rel}: '{field}' must be a non-empty list")
                continue
            for ref in refs:
                if not (ROOT / str(ref)).exists():
                    errors.append(f"{rel}: missing {field} path '{ref}'")

        commands = data.get("evidence_commands")
        if not isinstance(commands, list) or not commands:
            errors.append(f"{rel}: 'evidence_commands' must be a non-empty list")

        if data.get("status") == "published":
            if data.get("level") == "beginner" and not data.get("title"):
                warnings.append(f"{rel}: published beginner article is missing a title")

        body = path.read_text(encoding="utf-8")
        if "TODO" in body or "TBD" in body:
            errors.append(f"{rel}: contains TODO/TBD placeholder")

    # Validate repository-level docs for prohibited origin framing.
    for path in [ROOT / "README.md", ROOT / "AGENTS.md", *sorted((ROOT / "docs").rglob("*.md"))]:
        if not path.exists() or BLOG in path.parents or path == BLOG:
            continue
        validate_forbidden_terms(path, errors)

    for warning in warnings:
        print(f"WARN: {warning}")
    for error in errors:
        print(f"ERROR: {error}")

    if errors:
        print(f"\nBlog validation failed with {len(errors)} error(s).", file=sys.stderr)
        return 1

    print(f"Blog validation passed: {article_count} article(s), {len(md_files)} markdown file(s).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
