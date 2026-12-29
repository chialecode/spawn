"""Zero-dependency Gen-2 documentation, traceability, freshness, and hygiene gate for SPAWN.

Requires Python 3.12+ standard library only.
Validates:
1. Required root entrypoints and governance files exist (CLAUDE.md == '@AGENTS.md'), docs/ uses allowed subdirs, and retired manual registry is absent.
2. All relative Markdown links and fragment anchors resolve to real files/headings inside the repository.
3. Requirement / acceptance traceability and stage-cases consistency when docs/delivery/ manifests are present.
4. Four mechanical freshness guards: global.json .NET major parity, SpawnDatabase.cs CurrentSchemaVersion parity,
   anti-ghost-dependency check against Directory.Packages.props, and bilingual README.md <-> README.en.md parity (+ CE URL ban).
5. Managed files contain no sensitive artifacts, machine-specific personal/workspace paths, or external sibling repo leaks.
"""

from __future__ import annotations

import argparse
import base64
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from urllib.parse import unquote, urlsplit
import xml.etree.ElementTree as ET


EXCLUDED_DIRS = {
    ".git",
    ".local",
    ".vs",
    ".vscode",
    ".idea",
    ".venv",
    "venv",
    "__pycache__",
    ".pytest_cache",
    ".mypy_cache",
    ".ruff_cache",
    "bin",
    "obj",
    "publish",
    "artifacts",
    "out",
    "dist",
    "build",
    "TestResults",
    "BenchmarkDotNet.Artifacts",
    ".tools",
    "SPAWN_Vault",
    "node_modules",
    "vendor",
    "third-party",
    ".worktrees",
    "workers",
}

RETIRED_REGISTRY_FILE = "docs/governance/document-registry.json"

REQUIRED_ROOT_FILES = (
    "README.md",
    "README.en.md",
    "CHANGELOG.md",
    "AGENTS.md",
    "CLAUDE.md",
    "CONTRIBUTING.md",
    "DESIGN.md",
    "REVIEW.md",
    "SECURITY.md",
    "LESSONS.md",
    "LICENSE",
    "THIRD-PARTY-NOTICES.txt",
)

REQUIRED_DOCS_FILES = (
    "docs/README.md",
    "docs/project-baseline.md",
    "docs/governance/documentation-policy.md",
    "docs/requirements/product-requirements.md",
    "docs/engineering/delivery-plan.md",
    "docs/delivery/traceability.json",
    "scripts/check_docs.py",
)

REQUIRED_FILES = REQUIRED_ROOT_FILES + REQUIRED_DOCS_FILES

ALLOWED_DOCS_SUBDIRS = frozenset(
    {
        "assets",
        "decisions",
        "delivery",
        "design",
        "design-rules",
        "dev-rules",
        "engineering",
        "evidence",
        "governance",
        "guides",
        "modules",
        "product-rules",
        "reference",
        "requirements",
        "research",
        "templates",
    }
)

STAGES = {"M1": 1, "M2": 2, "M3": 3, "M4": 4, "M5": 5, "M6": 6}
STAGE_CASES_RE = re.compile(r"^docs/delivery/(m[1-6])-stage-cases\.json$")
DOTNET_MAJOR_RE = re.compile(r"\.NET[\s_]+(\d+)(?:\.\d+)?\b", re.I)
LIVE_SCHEMA_CONST_RE = re.compile(r"\bpublic\s+const\s+int\s+CurrentSchemaVersion\s*=\s*(\d+)\s*;")
DOC_SCHEMA_CONST_RE = re.compile(r"\bCurrentSchemaVersion\s*=\s*(\d+)\b")
DOC_SCHEMA_VER_RE = re.compile(
    r"(?i)(?:SQLite(?:[\s_]+WAL)?[\s_-]+(?:Schema[\s_]+)?|Schema[\s_]+)`?v(\d+)`?"
)
HISTORICAL_SCHEMA_CUE_RE = re.compile(
    r"(?:\bM[1-6]\b|自\s*Schema|迁移|历史|引入|\b(?:historical|migrated|prior|legacy)\b)",
    re.I,
)
PACKAGE_VERSION_RE = re.compile(r'<PackageVersion\s+[^>]*Include="([^"]+)"', re.I)
GHOST_DEPENDENCY_SPECS: tuple[tuple[str, re.Pattern[str], frozenset[str]], ...] = (
    ("WPF-UI", re.compile(r"\b(?:WPF-UI|wpfui)\b", re.I), frozenset({"wpf-ui", "wpfui"})),
    ("Nodify", re.compile(r"\bNodify\b", re.I), frozenset({"nodify"})),
    (
        "H.NotifyIcon",
        re.compile(r"\bH\.NotifyIcon(?:\.Wpf)?\b", re.I),
        frozenset({"h.notifyicon", "h.notifyicon.wpf"}),
    ),
)
GHOST_NEGATION_OR_PLANNED_RE = re.compile(
    r"(?:未安装|未引入|不引入|不依赖|未采用|移除|规划|远期|预留|计划|"
    r"\b(?:not installed|does not (?:use|install|include)|without|uninstalled|"
    r"planned|future|reserved|deferred|no longer)\b)",
    re.I,
)
H2_HEADING_RE = re.compile(r"^##[ \t]+(.+?)\s*#*\s*$", re.M)
DOCS_ASSET_REF_RE = re.compile(
    r"""(?:!\[[^\]\n]*\]\(\s*<?|(?:src|srcset)\s*=\s*["'])(docs/assets/[^"'\s)>]+)""",
    re.I,
)
INLINE_LINK_RE = re.compile(r"(?<!!)\[([^\]\n]+)\]\((<[^>]+>|[^\s)]+)(?:\s+\"[^\"]*\")?\)")
CJK_CHAR_RE = re.compile(r"[\u4e00-\u9fff]")
CE_EXTERNAL_DOWNLOAD_URL_RE = re.compile(
    r"https?://[^\s)\"'>]*(?:cheatengine\.org|github\.com/cheat-engine)",
    re.I,
)
BANNED_NUGET_PACKAGE_PREFIXES = (
    "reloaded",
    "sevenzipextractor",
    "sevenzipsharp",
    "squid-box.sevenzipsharp",
    "keystone",
    "keystoneengine",
    "memory.dll",
    "minhook",
    "easyhook",
    "squalr",
)

FORBIDDEN_FILE_PATTERNS = (
    re.compile(r"(?:^|/)\.env(?:\.(?!example$)[^/]+)?$", re.I),
    re.compile(r"\.(?:sqlite|sqlite3|db|db-wal|db-shm|sppk|pem|key|p12|pfx|snk|sec)$", re.I),
    re.compile(r"(?:^|/)id_(?:rsa|ed25519|ecdsa|dsa)(?:\.pub)?$", re.I),
)

ALLOWED_PUBLIC_KEY_PEMS = frozenset(
    {
        "release-keys/98ada0750903e1ab.pub.pem",
    }
)

TEXT_EXTENSIONS = {
    ".md",
    ".json",
    ".yml",
    ".yaml",
    ".py",
    ".cs",
    ".csproj",
    ".props",
    ".targets",
    ".sln",
    ".slnx",
    ".xaml",
    ".proto",
    ".ps1",
    ".nsi",
    ".nsh",
    ".sh",
    ".txt",
    ".editorconfig",
    ".gitattributes",
    ".gitignore",
}

CREATE_NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0
REF_HEADING_RE = re.compile(r"^#{2,4}[ \t]+([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)[ \t]*$", re.M)
EXTERNAL_URL_STRIP_RE = re.compile(r"https?://(?!(?:www\.)?github\.com/example-owner/)[^\s\"'<>`)]+", re.I)
PLAIN_ALPHA_NAME_RE = re.compile(r"[A-Za-z]+")

HYGIENE_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    (
        "Windows user profile absolute path",
        re.compile(r"(?<![A-Za-z0-9])[A-Za-z]:[\\/]Users[\\/]", re.I),
    ),
    (
        "personal workspace absolute path",
        re.compile(r"(?<![A-Za-z0-9])[A-Za-z]:[\\/](?:Code|Projects?|Work|Workspace|Repos?)[\\/]", re.I),
    ),
    (
        "Unix user home path",
        re.compile(r"(?<![A-Za-z0-9._/-])/(?:Users|home)/[A-Za-z0-9._-]+/"),
    ),
    (
        "private key PEM block",
        re.compile(r"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----"),
    ),
    (
        "OpenAI-style secret key",
        re.compile(r"\bsk-(?:proj-|ant-)?[A-Za-z0-9_-]{20,}\b"),
    ),
    (
        "GitHub personal/app token",
        re.compile(r"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b"),
    ),
    (
        "AWS access key ID",
        re.compile(r"\bAKIA[0-9A-Z]{16}\b"),
    ),
    (
        "credential-embedded URL",
        re.compile(r"https?://[^/\s:@\"'`]+:[^/\s@\"'`]+@[^/\s\"'`]+"),
    ),
)


def _clean_git_env() -> dict[str, str]:
    """Scrub inherited GIT_* variables so worktree/hook runs never redirect git queries."""
    return {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}


def _resolve_effective_repo_root(root: Path) -> Path:
    """Resolve the main repository root via git-common-dir when running inside a linked worktree."""
    if not (root / ".git").exists():
        return root
    try:
        proc = subprocess.run(
            ["git", "rev-parse", "--git-common-dir"],
            cwd=root,
            env=_clean_git_env(),
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=CREATE_NO_WINDOW,
            check=False,
        )
    except OSError:
        return root
    if proc.returncode != 0:
        return root
    raw = proc.stdout.strip()
    if not raw:
        return root
    common_dir = Path(raw)
    if not common_dir.is_absolute():
        common_dir = (root / common_dir).resolve()
    else:
        common_dir = common_dir.resolve()
    if common_dir.name == ".git" and common_dir.parent.is_dir():
        return common_dir.parent
    return root


def _build_strict_repo_pattern(cleaned: str) -> re.Pattern[str]:
    """Build exact word-boundary pattern for reference-index and distinctive sibling names."""
    if "/" in cleaned:
        return re.compile(
            rf"(?<![A-Za-z0-9_.-]){re.escape(cleaned)}(?![A-Za-z0-9_-]|\.[A-Za-z0-9])",
            re.I,
        )
    return re.compile(
        rf"(?<![A-Za-z0-9_.-]){re.escape(cleaned)}(?![A-Za-z0-9_(-]|\.[A-Za-z0-9])",
        re.I,
    )


def _build_sibling_context_pattern(cleaned: str) -> re.Pattern[str]:
    """Build context-aware pattern for single plain-alpha sibling repo names.

    Avoids false positives on ordinary English words/code identifiers while catching
    repository slugs, paths, channel/env identifiers, and explicit project mentions in linear time.
    """
    esc = re.escape(cleaned)
    trailing = r"(?![A-Za-z0-9_-]|\.[A-Za-z0-9])"
    open_zh = r"(?:\*\*|[《「『\"'`（(\u201c\u2018])"
    close_zh = r"(?:\*\*|[》」』\"'`）)\u201d\u2019])"
    open_en = r"(?:\*\*|[`\"'(\u201c\u2018])"
    close_en = r"(?:\*\*|[`\"'\u201d\u2019])"
    branches = (
        # 1a. Explicit Git hosting URL/SSH path (non-owner external URLs stripped beforehand)
        rf"(?<![A-Za-z0-9_.-])(?:(?:github|gitlab|gitee)\.com|bitbucket\.org|codeberg\.org)"
        rf"[/:][A-Za-z0-9_.-]+/{esc}(?:\.git)?{trailing}",
        # 1b. Owner/repo slug or explicit .git clone slug
        rf"(?<![A-Za-z0-9_.-])(?:example-owner/{esc}(?:\.git)?|(?:[A-Za-z0-9_.-]+/)?{esc}\.git){trailing}",
        # 2. Relative, reference, or workspace/project/repo directory paths (forward or backslash)
        rf"(?<![A-Za-z0-9_.-])(?:\.\.?[\\/]|(?:reference|projects?|repos?|workspace)[\\/]){esc}(?:\.git)?{trailing}",
        # 2b. Sibling package/channel identifier or uppercase environment variable
        rf"(?<![A-Za-z0-9_.-]){esc}-(?:cli|core|data|app|desktop|model|dev|test){trailing}",
        rf"(?<![A-Za-z0-9_]){esc}_(?:REFERENCE_DIR|DATA_DIR|DOCUMENTS_DIR|HOME|CHANNEL|IDENTITY|GATE_JOBS|QUIET)\b",
        # 3a. Explicit Chinese software/project/repo mention before <name>
        rf"(?:参考(?:项目|仓库|软件|应用|工具|实现|了)?|同级(?:项目|仓库|目录)?|本机(?:项目|仓库)?|"
        rf"隔壁(?:项目|仓库)?|借鉴了?|仿照了?|抄自|来自|类似|对标|(?:桌面|本地)应用|软件|项目|仓库)"
        rf"[ \t]*(?:[:：][ \t]*)?(?:{open_zh}[ \t]*)?{esc}{trailing}",
        # 3b. Explicit Chinese software/project/repo mention after <name>
        rf"(?<![A-Za-z0-9_.-]){esc}(?:{close_zh})?[ \t]*(?:[（(][ \t]*)?"
        rf"(?:(?:的[ \t]*)?(?:(?:同级|参考|本机|隔壁)[ \t]*)?"
        rf"(?:项目|仓库|软件|应用(?!到|于|至|在|了)|客户端|桌面端|服务端|代码库|源码|工程)|同级|参考)",
        # 3c. Chinese title-quoted <name>
        rf"[《「『][ \t]*{esc}[ \t]*[》」』]",
        # 4a. Explicit English software/project/repo mention before <name>
        rf"\b(?:sibling[ \t]+(?:repo(?:sitory)?|project|app|codebase)|"
        rf"reference[ \t]+(?:repo(?:sitory)?|project|app|codebase)|"
        rf"(?:repo(?:sitory)?|project|app|software|codebase)[ \t]+(?:named|called)|"
        rf"from[ \t]+(?:repo(?:sitory)?|project|app|codebase))"
        rf"(?::[ \t]*|[ \t]+)(?:{open_en})?{esc}{trailing}",
        # 4b. Explicit English software/project/repo mention after <name>
        rf"(?<![A-Za-z0-9_.-]){esc}(?:{close_en})?(?:['\u2019]s)?"
        rf"(?:[ \t]+(?:[（(][ \t]*)?|（[ \t]*)(?:(?:sibling|reference)[ \t]+)?"
        rf"(?:repo(?:sitory)?|project|codebase|app|software|client)\b",
    )
    return re.compile("|".join(branches), re.I)


def _is_sibling_reference_bucket(child: Path, sibling_dirs_lower: set[str]) -> bool:
    """Return True iff non-.git `reference/<child>` is clearly a sibling project bucket."""
    if (child / ".git").exists():
        return False
    if child.name.lower() in sibling_dirs_lower:
        return True
    if (child / "PROPOSALS.md").is_file():
        return True
    try:
        return next(child.iterdir(), None) is None
    except OSError:
        return False


def find_reference_index_file(
    root: Path,
    ref_dir_override: str | None = None,
    *,
    effective_root: Path | None = None,
) -> Path | None:
    """Locate external reference index file via --ref-dir, SPAWN_REFERENCE_DIR, or ancestor scan."""
    candidates = ("README.md", "INDEX.md", "REFERENCE.md")

    def probe_dir(directory: Path) -> Path | None:
        if not directory.is_dir():
            return None
        for name in candidates:
            candidate = directory / name
            if candidate.is_file():
                return candidate
        return None

    if ref_dir_override is not None and ref_dir_override.strip():
        return probe_dir(Path(ref_dir_override.strip()))

    # Linked worktrees share the same research catalog and source snapshots.
    common = subprocess.run(
        ["git", "-C", str(root), "rev-parse", "--path-format=absolute", "--git-common-dir"],
        capture_output=True, text=True, encoding="utf-8", check=False,
    )
    if common.returncode == 0:
        local_index = probe_dir(Path(common.stdout.strip()) / "local" / "research")
        if local_index is not None:
            return local_index

    env_dir = os.environ.get("SPAWN_REFERENCE_DIR", "").strip()
    if env_dir:
        return probe_dir(Path(env_dir))

    base_root = effective_root if effective_root is not None else _resolve_effective_repo_root(root)
    repo_name = base_root.name
    cur = base_root.parent
    for _ in range(6):
        found = probe_dir(cur / "reference" / repo_name)
        if found is not None:
            return found
        if cur.parent == cur:
            break
        cur = cur.parent
    return None


def load_forbidden_repo_terms(
    root: Path,
    ref_dir_override: str | None = None,
) -> tuple[list[tuple[str, re.Pattern[str], bool]], str]:
    """Load reference-index and sibling .git repo names dynamically without hardcoding any names."""
    effective_root = _resolve_effective_repo_root(root)
    self_names = {root.name.lower(), effective_root.name.lower()}
    self_slugs = {f"example-owner/{name}" for name in self_names}
    seen: set[str] = set()
    entries: list[tuple[str, re.Pattern[str], bool]] = []

    def add_term(term: str, *, strip_urls: bool, context_only: bool = False) -> None:
        cleaned = term.strip()
        key = cleaned.lower()
        if not cleaned or key in self_names or key in self_slugs or key in seen:
            return
        seen.add(key)
        pat = _build_sibling_context_pattern(cleaned) if context_only else _build_strict_repo_pattern(cleaned)
        entries.append((cleaned, pat, strip_urls))

    explicit_ref_dir: Path | None = None
    if ref_dir_override is not None and ref_dir_override.strip():
        explicit_ref_dir = Path(ref_dir_override.strip())
    else:
        env_dir = os.environ.get("SPAWN_REFERENCE_DIR", "").strip()
        if env_dir:
            explicit_ref_dir = Path(env_dir)
    explicit_override = explicit_ref_dir is not None

    ref_index = find_reference_index_file(root, ref_dir_override, effective_root=effective_root)
    ref_count = 0
    if ref_index is not None:
        try:
            raw = ref_index.read_text(encoding="utf-8-sig")
            for full in REF_HEADING_RE.findall(raw):
                before = len(entries)
                add_term(full, strip_urls=False)
                _, _, repo_part = full.partition("/")
                if len(repo_part) >= 5:
                    add_term(repo_part, strip_urls=False)
                ref_count += len(entries) - before
        except OSError:
            pass

    ref_entry_dir = (
        ref_index.parent
        if ref_index is not None
        else (explicit_ref_dir if explicit_ref_dir is not None and explicit_ref_dir.is_dir() else None)
    )
    if ref_entry_dir is not None and not (ref_entry_dir / "catalog.toml").is_file():
        try:
            for child in sorted(ref_entry_dir.iterdir()):
                if child.is_dir() and not child.name.startswith("."):
                    before = len(entries)
                    add_term(child.name, strip_urls=True)
                    ref_count += len(entries) - before
        except OSError:
            pass

    sibling_count = 0
    context_sibling_count = 0
    if not explicit_override:
        workspace_parent = effective_root.parent
        sibling_dirs_lower: set[str] = set()
        sibling_git_children: list[Path] = []
        if workspace_parent.is_dir():
            try:
                for child in sorted(workspace_parent.iterdir()):
                    if child.is_dir() and not child.name.startswith("."):
                        sibling_dirs_lower.add(child.name.lower())
                        if (child / ".git").exists():
                            sibling_git_children.append(child)
            except OSError:
                pass

        cur = workspace_parent
        for _ in range(4):
            ref_root = cur / "reference"
            if ref_root.is_dir():
                repo_ref_dir = ref_root / effective_root.name
                try:
                    ref_children = [
                        child
                        for child in sorted(ref_root.iterdir())
                        if child.is_dir() and not child.name.startswith(".")
                    ]
                except OSError:
                    ref_children = []
                is_per_project_ref_root = repo_ref_dir.is_dir() or any(
                    not (child / ".git").exists()
                    and (child.name.lower() in sibling_dirs_lower or (child / "PROPOSALS.md").is_file())
                    for child in ref_children
                )
                if repo_ref_dir.is_dir():
                    try:
                        for child in sorted(repo_ref_dir.iterdir()):
                            if child.is_dir() and not child.name.startswith("."):
                                before = len(entries)
                                add_term(child.name, strip_urls=True)
                                ref_count += len(entries) - before
                    except OSError:
                        pass
                try:
                    for child in ref_children:
                        before = len(entries)
                        use_context = (
                            is_per_project_ref_root
                            and _is_sibling_reference_bucket(child, sibling_dirs_lower)
                            and bool(PLAIN_ALPHA_NAME_RE.fullmatch(child.name.strip()))
                        )
                        add_term(child.name, strip_urls=True, context_only=use_context)
                        added = len(entries) - before
                        sibling_count += added
                        if use_context:
                            context_sibling_count += added
                except OSError:
                    pass
                break
            if cur.parent == cur:
                break
            cur = cur.parent

        for child in sibling_git_children:
            before = len(entries)
            use_context = bool(PLAIN_ALPHA_NAME_RE.fullmatch(child.name.strip()))
            add_term(child.name, strip_urls=True, context_only=use_context)
            added = len(entries) - before
            sibling_count += added
            if use_context:
                context_sibling_count += added

    if not entries:
        return [], "check_docs: no local reference index or sibling repos found; skipping reference-name check"
    context_note = f" ({context_sibling_count} context-matched)" if context_sibling_count else ""
    return (
        entries,
        f"check_docs: loaded {ref_count} reference-index term(s) and "
        f"{sibling_count} sibling-repo term(s){context_note}",
    )


def strip_fenced_blocks(text: str) -> str:
    """Remove fenced code blocks (backticks or tildes)."""
    out: list[str] = []
    fence: str | None = None
    for line in text.splitlines():
        mark = re.match(r"^ {0,3}(`{3,}|~{3,})", line)
        if fence is None and mark:
            fence = mark.group(1)
            continue
        if fence is not None:
            stripped = line.strip()
            if len(stripped) >= len(fence) and set(stripped) == {fence[0]}:
                fence = None
            continue
        out.append(line)
    return "\n".join(out)


def strip_inline_code(line: str) -> str:
    """Remove inline backtick code spans from a single line before link scanning."""
    return re.sub(r"(`+)([^`]*?)\1", "", line)


def collect_anchors(markdown_text: str) -> set[str]:
    """Collect GitHub-flavored heading slugs and explicit HTML id anchors."""
    content = strip_fenced_blocks(markdown_text)
    found: set[str] = set()
    counts: Counter[str] = Counter()
    for heading in re.findall(r"^ {0,3}#{1,6}\s+(.+?)\s*#*\s*$", content, re.M):
        clean = re.sub(r"<[^>]+>", "", heading)
        clean = re.sub(r"\[([^\]]+)\]\([^)]*\)", r"\1", clean)
        clean = clean.replace("`", "").strip().lower()
        slug = "".join(ch for ch in clean if ch.isalnum() or ch in "_-" or ch.isspace())
        slug = re.sub(r"\s", "-", slug)
        if slug:
            actual = f"{slug}-{counts[slug]}" if counts[slug] else slug
            found.add(actual)
            counts[slug] += 1
    for explicit_id in re.findall(r'<(?:a|h[1-6])\b[^>]*\bid=["\']([^"\']+)["\']', content, re.I):
        found.add(explicit_id)
        found.add(explicit_id.lower())
    return found


def _strip_code_wrapped_links(line: str) -> str:
    """Strip inline backtick spans containing Markdown link syntax while preserving linked code labels."""
    return re.sub(r"`[^`]*\]\([^`]*`", "", line)


def _check_toolchain_parity(root: Path, md_docs: dict[str, str], errors: list[str]) -> None:
    """Guard 1: global.json locked .NET major version matches README.md and README.en.md."""
    global_json = root / "global.json"
    if not global_json.is_file():
        return
    try:
        parsed = json.loads(global_json.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as exc:
        errors.append(f"global.json: invalid JSON ({exc})")
        return
    sdk_ver = str(parsed.get("sdk", {}).get("version", "")).strip()
    m = re.match(r"^(\d+)\.", sdk_ver)
    if not m:
        return
    expected_major = m.group(1)

    for readme in ("README.md", "README.en.md"):
        text = md_docs.get(readme)
        if text is None:
            continue
        prose = strip_fenced_blocks(text)
        majors = DOTNET_MAJOR_RE.findall(prose)
        if expected_major not in majors:
            errors.append(
                f"{readme}: missing locked .NET {expected_major} toolchain version (from global.json)"
            )
        for found in sorted(set(majors)):
            if found != expected_major:
                errors.append(
                    f"{readme}: .NET toolchain major version mismatch (.NET {found} != .NET {expected_major} in global.json)"
                )


def _check_schema_version_parity(
    root: Path,
    md_docs: dict[str, str],
    errors: list[str],
    *,
    require_design_citation: bool,
) -> None:
    """Guard 2: Live CurrentSchemaVersion from SpawnDatabase.cs matches docs/design/data-model.md and never drifts in READMEs/design/reference."""
    db_cs = root / "src" / "Spawn.Core" / "SpawnDatabase.cs"
    if not db_cs.is_file():
        return
    try:
        db_src = db_cs.read_text(encoding="utf-8-sig")
    except OSError as exc:
        errors.append(f"src/Spawn.Core/SpawnDatabase.cs: unreadable ({exc})")
        return
    m = LIVE_SCHEMA_CONST_RE.search(db_src)
    if not m:
        errors.append("src/Spawn.Core/SpawnDatabase.cs: missing CurrentSchemaVersion constant")
        return
    live_ver = int(m.group(1))

    # User-facing READMEs need not expose raw internal schema versions,
    # but any schema version cited there must still match live CurrentSchemaVersion.
    for readme in ("README.md", "README.en.md"):
        text = md_docs.get(readme)
        if text is None:
            continue
        prose = strip_fenced_blocks(text)
        cited = [int(v) for v in DOC_SCHEMA_VER_RE.findall(prose)]
        cited.extend(int(v) for v in DOC_SCHEMA_CONST_RE.findall(prose))
        for ver in sorted(set(cited)):
            if ver != live_ver:
                errors.append(
                    f"{readme}: SQLite Schema version mismatch (v{ver} != live CurrentSchemaVersion={live_ver})"
                )

    data_model = md_docs.get("docs/design/data-model.md")
    if data_model is None:
        if require_design_citation:
            errors.append(
                f"docs/design/data-model.md: missing file for live CurrentSchemaVersion = {live_ver}"
            )
    else:
        dm_prose = strip_fenced_blocks(data_model)
        const_hits = [int(v) for v in DOC_SCHEMA_CONST_RE.findall(dm_prose)]
        if live_ver not in const_hits:
            errors.append(
                f"docs/design/data-model.md: missing CurrentSchemaVersion = {live_ver}"
            )
        for ver in sorted(set(const_hits)):
            if ver != live_ver:
                errors.append(
                    f"docs/design/data-model.md: CurrentSchemaVersion mismatch ({ver} != live {live_ver})"
                )

        all_schema_vers: list[int] = list(const_hits)
        for lineno, line in enumerate(dm_prose.splitlines(), start=1):
            for clause in re.split(r"[；;。]", line):
                is_historical = bool(HISTORICAL_SCHEMA_CUE_RE.search(clause))
                for ver_str in DOC_SCHEMA_VER_RE.findall(clause):
                    ver = int(ver_str)
                    all_schema_vers.append(ver)
                    if ver != live_ver and not (is_historical and ver < live_ver):
                        errors.append(
                            f"docs/design/data-model.md:{lineno}: SQLite Schema version mismatch "
                            f"(v{ver} != live CurrentSchemaVersion={live_ver})"
                        )
        if all_schema_vers and max(all_schema_vers) != live_ver:
            errors.append(
                f"docs/design/data-model.md: highest referenced Schema v{max(all_schema_vers)} "
                f"!= live CurrentSchemaVersion={live_ver}"
            )

    # Other active design/reference docs must not cite stale non-historical schema versions.
    for rel, text in sorted(md_docs.items()):
        if rel == "docs/design/data-model.md" or not rel.startswith(("docs/design/", "docs/reference/")):
            continue
        doc_prose = strip_fenced_blocks(text)
        for ver in sorted(set(int(v) for v in DOC_SCHEMA_CONST_RE.findall(doc_prose))):
            if ver != live_ver:
                errors.append(
                    f"{rel}: CurrentSchemaVersion mismatch ({ver} != live {live_ver})"
                )
        for lineno, line in enumerate(doc_prose.splitlines(), start=1):
            for clause in re.split(r"[；;。]", line):
                is_historical = bool(HISTORICAL_SCHEMA_CUE_RE.search(clause))
                for ver_str in DOC_SCHEMA_VER_RE.findall(clause):
                    ver = int(ver_str)
                    if ver != live_ver and not (is_historical and ver < live_ver):
                        errors.append(
                            f"{rel}:{lineno}: SQLite Schema version mismatch "
                            f"(v{ver} != live CurrentSchemaVersion={live_ver})"
                        )


def _check_anti_ghost_dependencies(root: Path, md_docs: dict[str, str], errors: list[str]) -> None:
    """Guard 3: READMEs must not affirmatively claim uninstalled WPF-UI/Nodify/H.NotifyIcon."""
    props_path = root / "Directory.Packages.props"
    if not props_path.is_file():
        return
    try:
        props_text = props_path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        errors.append(f"Directory.Packages.props: unreadable ({exc})")
        return
    installed_lower = {pkg.strip().lower() for pkg in PACKAGE_VERSION_RE.findall(props_text)}

    for readme in ("README.md", "README.en.md"):
        text = md_docs.get(readme)
        if text is None:
            continue
        in_fence = False
        fence_char = ""
        fence_len = 0
        for lineno, line in enumerate(text.splitlines(), start=1):
            mark = re.match(r"^ {0,3}(`{3,}|~{3,})", line)
            if not in_fence and mark:
                in_fence = True
                fence_char = mark.group(1)[0]
                fence_len = len(mark.group(1))
                continue
            if in_fence:
                stripped = line.strip()
                if len(stripped) >= fence_len and set(stripped) == {fence_char}:
                    in_fence = False
                continue
            for label, pat, pkg_ids in GHOST_DEPENDENCY_SPECS:
                if pkg_ids & installed_lower:
                    continue
                if pat.search(line) and not GHOST_NEGATION_OR_PLANNED_RE.search(line):
                    errors.append(
                        f"{readme}:{lineno}: ghost/uninstalled dependency '{label}' claimed outside "
                        "explicit negation/planned context (not in Directory.Packages.props)"
                    )


def _check_bilingual_readme_parity_and_compliance(
    root: Path,
    md_docs: dict[str, str],
    errors: list[str],
) -> None:
    """Guard 4: README.md <-> README.en.md H2 parity, mutual switcher, docs/assets/* parity, (zh-CN) tags, CE URL ban."""
    for rel, text in sorted(md_docs.items()):
        if rel in {"README.md", "README.en.md"} or rel.startswith("docs/guides/"):
            if CE_EXTERNAL_DOWNLOAD_URL_RE.search(text):
                errors.append(
                    f"{rel}: forbidden external Cheat Engine download/homepage URL (strict Mode C compliance)"
                )

    zh_text = md_docs.get("README.md")
    en_text = md_docs.get("README.en.md")
    if zh_text is None or en_text is None:
        return

    zh_prose = strip_fenced_blocks(zh_text)
    en_prose = strip_fenced_blocks(en_text)

    zh_h2 = H2_HEADING_RE.findall(zh_prose)
    en_h2 = H2_HEADING_RE.findall(en_prose)
    if not zh_h2 or len(zh_h2) != len(en_h2):
        errors.append(
            f"bilingual README H2 count mismatch: README.md has {len(zh_h2)}, README.en.md has {len(en_h2)}"
        )

    zh_targets = {
        urlsplit(m.group(2).strip("<>")).path.lstrip("./")
        for m in INLINE_LINK_RE.finditer(zh_prose)
    }
    en_targets = {
        urlsplit(m.group(2).strip("<>")).path.lstrip("./")
        for m in INLINE_LINK_RE.finditer(en_prose)
    }
    if "README.en.md" not in zh_targets:
        errors.append("README.md: missing language switcher link to README.en.md")
    if "README.md" not in en_targets:
        errors.append("README.en.md: missing language switcher link to README.md")

    zh_assets = set(DOCS_ASSET_REF_RE.findall(zh_prose))
    en_assets = set(DOCS_ASSET_REF_RE.findall(en_prose))
    for asset in sorted(zh_assets | en_assets):
        asset_path = (root / asset).resolve()
        if not asset_path.is_relative_to(root) or not asset_path.is_file():
            errors.append(f"README docs/assets image missing on disk: {asset}")
    if zh_assets != en_assets:
        only_zh = sorted(zh_assets - en_assets)
        only_en = sorted(en_assets - zh_assets)
        errors.append(
            f"bilingual README docs/assets image mismatch (only in README.md: {only_zh}; only in README.en.md: {only_en})"
        )

    for line in en_prose.splitlines():
        cleaned = _strip_code_wrapped_links(line)
        for match in INLINE_LINK_RE.finditer(cleaned):
            label = match.group(1)
            raw_target = match.group(2).strip("<>")
            parsed = urlsplit(raw_target)
            if parsed.scheme or parsed.netloc or not parsed.path:
                continue
            dest = (root / unquote(parsed.path)).resolve()
            if not dest.is_relative_to(root) or not dest.is_file():
                continue
            dest_rel = dest.relative_to(root).as_posix()
            if (
                not dest_rel.startswith("docs/")
                or dest_rel.startswith("docs/assets/")
                or dest_rel.endswith(".en.md")
            ):
                continue
            target_text = md_docs.get(dest_rel)
            if target_text is None:
                try:
                    target_text = dest.read_text(encoding="utf-8-sig")
                except (OSError, UnicodeDecodeError):
                    target_text = ""
            if CJK_CHAR_RE.search(target_text):
                trailing = cleaned[match.end() : match.end() + 16]
                if "(zh-CN)" not in label and "(zh-CN)" not in trailing:
                    errors.append(
                        f"README.en.md: link to Chinese-only doc '{dest_rel}' missing '(zh-CN)' marker"
                    )


def _check_third_party_notices_coverage(root: Path, errors: list[str]) -> None:
    """Guard 5: Every NuGet PackageVersion in Directory.Packages.props must be attributed in THIRD-PARTY-NOTICES.txt."""
    props_path = root / "Directory.Packages.props"
    notices_path = root / "THIRD-PARTY-NOTICES.txt"
    if not props_path.is_file() or not notices_path.is_file():
        return
    try:
        props_text = props_path.read_text(encoding="utf-8-sig")
        notices_text = notices_path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        errors.append(f"THIRD-PARTY-NOTICES.txt: unreadable ({exc})")
        return

    try:
        xml_root = ET.fromstring(props_text)
    except ET.ParseError as exc:
        errors.append(f"Directory.Packages.props: invalid XML ({exc})")
        return

    declared_packages: list[str] = []
    seen_lower: set[str] = set()
    for elem in xml_root.iter():
        if elem.tag.split("}")[-1] != "PackageVersion":
            continue
        pkg_id = (elem.attrib.get("Include") or "").strip()
        if not pkg_id:
            continue
        lower = pkg_id.lower()
        if lower in seen_lower:
            continue
        seen_lower.add(lower)
        declared_packages.append(pkg_id)

    for pkg_id in declared_packages:
        lower = pkg_id.lower()
        if any(lower == pref or lower.startswith(pref + ".") for pref in BANNED_NUGET_PACKAGE_PREFIXES):
            errors.append(f"Directory.Packages.props: banned copyleft/memory-hook NuGet package '{pkg_id}'")
        pkg_re = re.compile(rf"(?<![A-Za-z0-9_.-]){re.escape(pkg_id)}(?![A-Za-z0-9_.-])", re.I)
        if not pkg_re.search(notices_text):
            errors.append(
                f"THIRD-PARTY-NOTICES.txt: missing attribution for NuGet package '{pkg_id}' "
                "declared in Directory.Packages.props"
            )


def _validate_allowed_public_key_pem(rel: str, pem_bytes: bytes, errors: list[str], *, prefix: str = "") -> None:
    try:
        pem_text = pem_bytes.decode("utf-8")
    except UnicodeDecodeError as exc:
        errors.append(f"{prefix}{rel}: failed to read UTF-8 public key PEM ({exc})")
        return
    if pem_bytes.startswith(b"\xef\xbb\xbf"):
        errors.append(f"{prefix}{rel}: public key PEM must not contain UTF-8 BOM")
    if "\r" in pem_text:
        errors.append(f"{prefix}{rel}: public key PEM must use LF line endings")
    if "PRIVATE KEY" in pem_text.upper():
        errors.append(f"{prefix}{rel}: allowed public key PEM must NEVER contain a private key")
    if not (
        pem_text.startswith("-----BEGIN PUBLIC KEY-----\n")
        and pem_text.rstrip("\n").endswith("-----END PUBLIC KEY-----")
    ):
        errors.append(f"{prefix}{rel}: allowed PEM must be a strict SubjectPublicKeyInfo PUBLIC KEY block")
    elif rel.startswith("release-keys/") and rel.endswith(".pub.pem"):
        expected_key_id = Path(rel).name.removesuffix(".pub.pem")
        b64_body = "".join(
            ln.strip() for ln in pem_text.splitlines() if ln.strip() and not ln.startswith("-----")
        )
        try:
            actual_key_id = hashlib.sha256(base64.b64decode(b64_body, validate=True)).hexdigest()[:16]
        except ValueError as exc:
            errors.append(f"{prefix}{rel}: invalid base64 in public key PEM ({exc})")
        else:
            if actual_key_id != expected_key_id:
                errors.append(
                    f"{prefix}{rel}: public key filename keyId {expected_key_id!r} "
                    f"does not match SPKI SHA-256 prefix {actual_key_id!r}"
                )


def _is_scannable_text_path(rel: str) -> bool:
    name = rel.rsplit("/", 1)[-1]
    suffix = Path(name).suffix.lower()
    is_named_config = name in {".editorconfig", ".gitattributes", ".gitignore", "LICENSE"}
    return suffix in TEXT_EXTENSIONS or is_named_config


def _scan_text_hygiene(
    rel: str,
    raw_content: str,
    forbidden_terms: list[tuple[str, re.Pattern[str], bool]],
    errors: list[str],
    *,
    prefix: str = "",
) -> None:
    if rel == "scripts/check_docs.py":
        return
    for label, pattern in HYGIENE_PATTERNS:
        found_match = pattern.search(raw_content)
        if found_match:
            line_no = raw_content.count("\n", 0, found_match.start()) + 1
            errors.append(f"{prefix}{rel}:{line_no}: forbidden {label}")

    if (rel in {"README.md", "README.en.md"} or rel.startswith("docs/guides/")) and prefix:
        if CE_EXTERNAL_DOWNLOAD_URL_RE.search(raw_content):
            errors.append(
                f"{prefix}{rel}: forbidden external Cheat Engine download/homepage URL (strict Mode C compliance)"
            )

    if forbidden_terms:
        stripped_urls_text = EXTERNAL_URL_STRIP_RE.sub(" ", raw_content)
        stripped_urls_lower = stripped_urls_text.lower()
        raw_lower = raw_content.lower()
        for term, term_re, strip_urls in forbidden_terms:
            haystack_lower = stripped_urls_lower if strip_urls else raw_lower
            if term.isascii() and term.lower() not in haystack_lower:
                continue
            haystack = stripped_urls_text if strip_urls else raw_content
            found_term = term_re.search(haystack)
            if found_term:
                line_no = haystack.count("\n", 0, found_term.start()) + 1
                errors.append(f"{prefix}{rel}:{line_no}: forbidden reference or sibling repository name ({term})")


def _read_git_index_blobs(root: Path, oids: list[str]) -> dict[str, bytes]:
    """Read staged git blobs in a single batched `git cat-file --batch` invocation (never per-file `git show`)."""
    unique_oids = list(dict.fromkeys(oids))
    if not unique_oids:
        return {}
    batch_input = ("\n".join(unique_oids) + "\n").encode("ascii")
    try:
        proc = subprocess.run(
            ["git", "cat-file", "--batch"],
            cwd=root,
            env=_clean_git_env(),
            input=batch_input,
            capture_output=True,
            creationflags=CREATE_NO_WINDOW,
            check=False,
        )
    except OSError:
        return {}
    if proc.returncode != 0 or not proc.stdout:
        return {}

    buf = proc.stdout
    pos = 0
    total_len = len(buf)
    blobs: dict[str, bytes] = {}
    while pos < total_len:
        nl = buf.find(b"\n", pos)
        if nl < 0:
            break
        header = buf[pos:nl].decode("ascii", errors="replace").strip()
        pos = nl + 1
        if not header:
            continue
        parts = header.split()
        if len(parts) >= 2 and parts[1] == "missing":
            continue
        if len(parts) < 3:
            break
        oid, kind, size_str = parts[0], parts[1], parts[2]
        try:
            size = int(size_str)
        except ValueError:
            break
        if pos + size > total_len:
            break
        payload = buf[pos : pos + size]
        pos += size
        if pos < total_len and buf[pos : pos + 1] == b"\n":
            pos += 1
        if kind == "blob":
            blobs[oid] = payload
    return blobs


def _scan_git_index_snapshots(
    root: Path,
    forbidden_terms: list[tuple[str, re.Pattern[str], bool]],
    errors: list[str],
) -> int:
    """Scan Git Index staged snapshots in batch so staged-only leaks cannot slip past a clean working tree."""
    if not (root / ".git").exists():
        return 0
    try:
        proc = subprocess.run(
            ["git", "ls-files", "--stage", "-z"],
            cwd=root,
            env=_clean_git_env(),
            stdin=subprocess.DEVNULL,
            capture_output=True,
            creationflags=CREATE_NO_WINDOW,
            check=False,
        )
    except OSError:
        return 0
    if proc.returncode != 0 or not proc.stdout:
        return 0

    staged_entries: list[tuple[str, str]] = []
    oids_to_fetch: list[str] = []

    for raw_entry in proc.stdout.split(b"\x00"):
        if not raw_entry:
            continue
        tab_idx = raw_entry.find(b"\t")
        if tab_idx <= 0:
            continue
        meta = raw_entry[:tab_idx].decode("ascii", errors="replace").split()
        if len(meta) < 3:
            continue
        mode, oid = meta[0], meta[1]
        if mode == "160000":
            continue
        rel = raw_entry[tab_idx + 1 :].decode("utf-8", errors="surrogateescape").replace("\\", "/")
        parts = rel.split("/")
        if any(part in EXCLUDED_DIRS or part.lower().startswith("benchmarkdotnet") for part in parts[:-1]):
            continue

        if rel in ALLOWED_PUBLIC_KEY_PEMS:
            staged_entries.append((rel, oid))
            oids_to_fetch.append(oid)
            continue

        for forbidden_pat in FORBIDDEN_FILE_PATTERNS:
            if forbidden_pat.search(rel):
                errors.append(f"[staged] {rel}: forbidden sensitive, certificate, or database file in repository")
                break

        if _is_scannable_text_path(rel) and rel != "scripts/check_docs.py":
            staged_entries.append((rel, oid))
            oids_to_fetch.append(oid)

    blobs = _read_git_index_blobs(root, oids_to_fetch)
    scanned_staged = 0
    for rel, oid in staged_entries:
        raw_bytes = blobs.get(oid)
        if raw_bytes is None:
            continue
        if rel in ALLOWED_PUBLIC_KEY_PEMS:
            _validate_allowed_public_key_pem(rel, raw_bytes, errors, prefix="[staged] ")
            scanned_staged += 1
            continue
        try:
            raw_content = raw_bytes.decode("utf-8-sig")
        except UnicodeDecodeError:
            continue
        scanned_staged += 1
        _scan_text_hygiene(rel, raw_content, forbidden_terms, errors, prefix="[staged] ")

    return scanned_staged


def check_repository(
    root: Path,
    *,
    ref_dir_override: str | None = None,
    check_registry: bool = True,
) -> tuple[list[str], dict[str, int]]:
    root = root.resolve()
    errors: list[str] = []

    def safe_repo_file(rel_path: str, context: str) -> Path | None:
        if not isinstance(rel_path, str) or not rel_path or "\\" in rel_path or rel_path.startswith("/"):
            errors.append(f"{context}: invalid portable repository path: {rel_path!r}")
            return None
        resolved = (root / rel_path).resolve()
        if not resolved.is_relative_to(root):
            errors.append(f"{context}: path escapes repository root: {rel_path}")
            return None
        if not resolved.is_file():
            errors.append(f"{context}: missing file: {rel_path}")
            return None
        return resolved

    def load_json_object(rel_path: str) -> dict:
        target = safe_repo_file(rel_path, "json")
        if target is None:
            return {}
        try:
            parsed = json.loads(target.read_text(encoding="utf-8-sig"))
            if not isinstance(parsed, dict):
                errors.append(f"{rel_path}: top-level JSON value must be an object")
                return {}
            return parsed
        except (OSError, ValueError) as exc:
            errors.append(f"{rel_path}: invalid JSON ({exc})")
            return {}

    # 1. Check required root & governance files.
    if check_registry:
        for req_file in REQUIRED_FILES:
            safe_repo_file(req_file, "required-files")

    # Walk repository once to collect owned Markdown, governed JSON, and all managed files.
    md_docs: dict[str, str] = {}
    governed_json_paths: set[str] = set()
    all_files: list[tuple[str, Path]] = []

    for dirpath, dirnames, filenames in os.walk(root, followlinks=False):
        dirnames[:] = sorted(
            d for d in dirnames if d not in EXCLUDED_DIRS and not d.lower().startswith("benchmarkdotnet")
        )
        for fname in sorted(filenames):
            fpath = Path(dirpath) / fname
            rel = fpath.relative_to(root).as_posix()
            resolved = fpath.resolve()
            if not resolved.is_relative_to(root):
                errors.append(f"{rel}: symlink escapes repository root")
                continue
            all_files.append((rel, fpath))
            if fname.lower().endswith(".md"):
                try:
                    md_docs[rel] = fpath.read_text(encoding="utf-8-sig")
                except (OSError, UnicodeDecodeError) as exc:
                    errors.append(f"{rel}: failed to read UTF-8 Markdown ({exc})")
            elif fname.lower().endswith(".json") and (rel.startswith("docs/") or rel.startswith(".github/")):
                governed_json_paths.add(rel)
                try:
                    json.loads(fpath.read_text(encoding="utf-8-sig"))
                except (OSError, UnicodeDecodeError, ValueError) as exc:
                    errors.append(f"{rel}: invalid JSON syntax ({exc})")

    if "CLAUDE.md" in md_docs and md_docs["CLAUDE.md"].strip() != "@AGENTS.md":
        errors.append("CLAUDE.md: must contain only '@AGENTS.md'")

    # 2. Gen-2 automated governance: enforce allowed docs/ subdirectories and retired registry absence.
    if (root / RETIRED_REGISTRY_FILE).exists():
        errors.append(
            f"{RETIRED_REGISTRY_FILE}: retired manual registry must be removed (Gen-2 automated governance)"
        )
    docs_dir = root / "docs"
    if docs_dir.is_dir():
        for child in sorted(docs_dir.iterdir()):
            if child.is_dir() and child.name not in EXCLUDED_DIRS and not child.name.startswith("."):
                if child.name not in ALLOWED_DOCS_SUBDIRS:
                    errors.append(
                        f"docs/{child.name}: disallowed docs/ subdirectory "
                        f"(allowed: {', '.join(sorted(ALLOWED_DOCS_SUBDIRS))})"
                    )

    # 3. Validate Markdown inline links and anchors.
    anchor_cache: dict[str, set[str]] = {}

    def get_anchors(rel_md: str) -> set[str]:
        if rel_md not in anchor_cache:
            anchor_cache[rel_md] = collect_anchors(md_docs.get(rel_md, ""))
        return anchor_cache[rel_md]

    link_pattern = re.compile(r"!?\[[^\]\n]+\]\((<[^>]+>|[^\s)]+)(?:\s+\"[^\"]*\")?\)")
    ref_def_pattern = re.compile(r"^\s*\[[^\]]+\]:\s+\S+", re.M)

    for rel_md, raw_text in sorted(md_docs.items()):
        prose_block = strip_fenced_blocks(raw_text)
        clean_lines = [strip_inline_code(line) for line in prose_block.splitlines()]
        clean_prose = "\n".join(clean_lines)

        if ref_def_pattern.search(clean_prose):
            errors.append(f"{rel_md}: reference-style link definitions are disallowed; use inline links")

        for match in link_pattern.finditer(clean_prose):
            raw_target = match.group(1).strip("<>").strip()
            if not raw_target:
                errors.append(f"{rel_md}: empty Markdown link target")
                continue
            parsed = urlsplit(raw_target)
            if parsed.scheme or parsed.netloc:
                continue
            if "\\" in parsed.path or parsed.path.startswith("/"):
                errors.append(f"{rel_md}: non-portable link path (use relative '/' path): {raw_target}")
                continue
            dest = (
                ((root / rel_md).parent / unquote(parsed.path)).resolve()
                if parsed.path
                else (root / rel_md).resolve()
            )
            if not dest.is_relative_to(root) or not dest.is_file():
                errors.append(f"{rel_md}: broken relative link -> {raw_target}")
                continue
            if parsed.fragment and dest.suffix.lower() == ".md":
                dest_rel = dest.relative_to(root).as_posix()
                frag = unquote(parsed.fragment)
                valid_anchors = get_anchors(dest_rel)
                if frag not in valid_anchors and frag.lower() not in valid_anchors:
                    errors.append(f"{rel_md}: missing anchor #{frag} in {dest_rel}")

    # 4. Validate requirements & traceability consistency.
    req_doc = md_docs.get("docs/requirements/product-requirements.md", "")
    defined_reqs = re.findall(r"^\|\s*`?((?:REQ-[A-Z]+|NFR)-\d+)`?\s*\|", req_doc, re.M)
    for rid, cnt in Counter(defined_reqs).items():
        if cnt > 1:
            errors.append(f"docs/requirements/product-requirements.md: duplicate ID {rid}")

    plan_doc = md_docs.get("docs/engineering/delivery-plan.md", "")
    defined_acs = set(re.findall(r"\bAC-\d+[a-z]?\b", plan_doc))

    trace_path = root / "docs/delivery/traceability.json"
    if trace_path.is_file():
        trace = load_json_object("docs/delivery/traceability.json")
        trace_items = trace.get("requirements")
        if not isinstance(trace_items, list) or not trace_items:
            errors.append("docs/delivery/traceability.json: 'requirements' must be a non-empty list")
            trace_items = []
        traced_ids: Counter[str] = Counter()
        req_set = set(defined_reqs)
        for item in trace_items:
            if not isinstance(item, dict):
                errors.append("docs/delivery/traceability.json: requirement entry must be an object")
                continue
            rid = str(item.get("id") or item.get("reqId") or "")
            traced_ids[rid] += 1
            if req_set and rid not in req_set:
                errors.append(f"traceability.json: unknown requirement ID {rid!r}")
            stage_val = item.get("stage") or item.get("milestone")
            if isinstance(stage_val, str) and stage_val not in STAGES:
                errors.append(f"traceability.json ({rid}): invalid stage {stage_val!r}")
            for path_field in ("decisions", "design", "designDocs", "modules", "moduleSpecs", "evidence"):
                field_val = item.get(path_field)
                if isinstance(field_val, list):
                    for ref_p in field_val:
                        safe_repo_file(str(ref_p), f"traceability.json ({rid}.{path_field})")
                elif isinstance(field_val, str) and field_val:
                    safe_repo_file(field_val, f"traceability.json ({rid}.{path_field})")
            ac_list = item.get("acceptance") or item.get("acceptanceCriteria") or []
            if defined_acs and isinstance(ac_list, list):
                for ac_id in ac_list:
                    if str(ac_id) not in defined_acs:
                        errors.append(f"traceability.json ({rid}): unknown acceptance ID {ac_id!r}")
        for missing_req in sorted(req_set - set(traced_ids.keys())):
            errors.append(f"traceability.json: untracked requirement {missing_req}")
        for dup_req, cnt in sorted(traced_ids.items()):
            if cnt > 1:
                errors.append(f"traceability.json: duplicate traced requirement {dup_req}")

    # 4b. Validate every stage cases manifest under docs/delivery/m[1-6]-stage-cases.json.
    delivery_dir = root / "docs" / "delivery"
    if delivery_dir.is_dir():
        req_lookup = set(defined_reqs)
        for case_path in sorted(delivery_dir.glob("m*-stage-cases.json")):
            stage_cases_rel = case_path.relative_to(root).as_posix()
            if not STAGE_CASES_RE.fullmatch(stage_cases_rel):
                continue
            stage_cases = load_json_object(stage_cases_rel)
            if stage_cases.get("schemaVersion") != 1:
                errors.append(f"{stage_cases_rel}: expected schemaVersion == 1")
            case_ids: Counter[str] = Counter()
            for case_obj in stage_cases.get("cases", []):
                if not isinstance(case_obj, dict):
                    errors.append(f"{stage_cases_rel}: case entry must be an object")
                    continue
                cid = str(case_obj.get("id") or "")
                case_ids[cid] += 1
                for r_ref in case_obj.get("requirements", []):
                    if req_lookup and str(r_ref) not in req_lookup:
                        errors.append(f"{stage_cases_rel} ({cid}): unknown requirement {r_ref!r}")
                for a_ref in case_obj.get("acceptance", []):
                    if defined_acs and str(a_ref) not in defined_acs:
                        errors.append(f"{stage_cases_rel} ({cid}): unknown acceptance {a_ref!r}")
            for cid, cnt in sorted(case_ids.items()):
                if not cid or cnt > 1:
                    errors.append(f"{stage_cases_rel}: invalid or duplicate case ID {cid!r}")

    # 4c. Five zero-dep CI mechanical freshness & compliance guards.
    _check_toolchain_parity(root, md_docs, errors)
    _check_schema_version_parity(root, md_docs, errors, require_design_citation=check_registry)
    _check_anti_ghost_dependencies(root, md_docs, errors)
    _check_bilingual_readme_parity_and_compliance(root, md_docs, errors)
    _check_third_party_notices_coverage(root, errors)

    workflows_dir = root / ".github" / "workflows"
    if workflows_dir.is_dir():
        for wf_file in sorted(workflows_dir.glob("*.y*ml")):
            wf_rel = wf_file.relative_to(root).as_posix()
            wf_text = wf_file.read_text(encoding="utf-8-sig")
            if not re.search(r"^permissions\s*:", wf_text, re.M):
                errors.append(f"{wf_rel}: must explicitly declare top-level 'permissions:'")
            for uses_match in re.finditer(r"^\s*-?\s*uses:\s*([^\s#]+)", wf_text, re.M):
                uses_ref = uses_match.group(1).strip("\"'")
                if not uses_ref.startswith("./") and not re.search(r"@[0-9a-f]{40}$", uses_ref):
                    errors.append(f"{wf_rel}: third-party action must pin full 40-hex commit SHA ({uses_ref})")

    pr_template = root / ".github" / "PULL_REQUEST_TEMPLATE.md"
    if pr_template.is_file():
        pr_bytes = pr_template.read_bytes()
        if pr_bytes.startswith(b"\xef\xbb\xbf"):
            errors.append(".github/PULL_REQUEST_TEMPLATE.md: must not contain UTF-8 BOM")
        if b"\r\n" in pr_bytes:
            errors.append(".github/PULL_REQUEST_TEMPLATE.md: must use LF line endings")
        pr_text = pr_bytes.decode("utf-8", errors="replace")
        if re.search(r"^\s*-\s*\[[ xX]\]", pr_text, re.M):
            errors.append(
                ".github/PULL_REQUEST_TEMPLATE.md: must use plain '-' bullets without '- [ ]' / '- [x]' tasklist checkboxes"
            )

    # 5. Repository file & text hygiene scan (working tree + batched Git Index dual-snapshot).
    forbidden_terms, _info_msg = load_forbidden_repo_terms(root, ref_dir_override)
    scanned_text_count = 0
    for rel, fpath in all_files:
        if rel in ALLOWED_PUBLIC_KEY_PEMS:
            try:
                pem_bytes = fpath.read_bytes()
            except OSError as exc:
                errors.append(f"{rel}: failed to read UTF-8 public key PEM ({exc})")
            else:
                _validate_allowed_public_key_pem(rel, pem_bytes, errors)
        else:
            for forbidden_pat in FORBIDDEN_FILE_PATTERNS:
                if forbidden_pat.search(rel):
                    errors.append(f"{rel}: forbidden sensitive, certificate, or database file in repository")

        if not _is_scannable_text_path(rel):
            continue
        try:
            raw_content = fpath.read_text(encoding="utf-8-sig")
        except (OSError, UnicodeDecodeError):
            continue
        scanned_text_count += 1
        _scan_text_hygiene(rel, raw_content, forbidden_terms, errors)

    staged_scanned_count = _scan_git_index_snapshots(root, forbidden_terms, errors)

    stats = {
        "markdown": len(md_docs),
        "json": len(governed_json_paths),
        "requirements": len(set(defined_reqs)),
        "scanned_files": scanned_text_count,
        "staged_files": staged_scanned_count,
    }
    return errors, stats


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--root",
        type=Path,
        default=Path(__file__).resolve().parents[1],
        help="Repository root directory to validate.",
    )
    parser.add_argument(
        "--ref-dir",
        type=str,
        default=None,
        help="Optional external reference index directory override.",
    )
    parser.add_argument(
        "--no-registry-check",
        action="store_true",
        help="Skip required root/docs files check (for isolated fixture tests).",
    )
    args = parser.parse_args(argv)
    try:
        errors, stats = check_repository(
            args.root,
            ref_dir_override=args.ref_dir,
            check_registry=not args.no_registry_check,
        )
    except Exception as exc:  # pragma: no cover - defensive CLI guard
        print(f"FAIL: unexpected checker error: {exc}", file=sys.stderr)
        return 1

    if errors:
        for err in errors:
            print(f"FAIL: {err}", file=sys.stderr)
        print(
            f"\nSUMMARY: FAILED with {len(errors)} issue(s) across "
            f"{stats['markdown']} Markdown and {stats['json']} governed JSON files.",
            file=sys.stderr,
        )
        return 1

    print(
        f"PASS: {stats['markdown']} Markdown docs, {stats['json']} governed JSON files, "
        f"{stats['requirements']} requirements, {stats['scanned_files']} text files verified — "
        "Gen-2 governance, links, anchors, traceability, freshness guards, and hygiene clean."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
