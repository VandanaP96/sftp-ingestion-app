"""
utils/intake_rules.py
File review rules shared with the Meduit MDM desktop app (File Intake), ported 1:1 so both
screens decide the same way. Pure functions only: no Snowflake, no Streamlit, so they can be
tested on their own.

- File name patterns: a file name with its numbers masked ("RMP PM Placements ######.xlsx").
- Pattern routes: where the stage upload service stages a pattern's files (CFG_SYSTEM_CONFIG
  rows "intake_route:CLIENT:ENABLE:hash", read by the ShareNormalizer). Keep identical to the
  desktop app (Core/Stages/IntakeRoutes.cs) and the ShareNormalizer's StageUploadService.
- Enable folder matching ("EPIC STE" is the feed EPICSTE) and the pipeline's feed key.
"""

import hashlib
import json
import re
from dataclasses import dataclass, field, replace
from datetime import datetime
from typing import List, Optional


# -- file name patterns ------------------------------------------------------------------------

_SPACES = re.compile(r"\s+")
_COPY_SUFFIX = re.compile(r"\s*\(\d+\)$")
_DIGITS = re.compile(r"\d+")
_HASHES = re.compile(r"#+")


def _split_ext(name: str):
    dot = name.rfind(".")
    if dot > 0 and dot >= len(name) - 6 and all(c.isalnum() for c in name[dot + 1:]):
        return name[:dot].rstrip(), name[dot:]
    return name, ""


def pattern_of(file_name: Optional[str]) -> str:
    """'RMP PM Placements ######-###### (DETAIL).xlsx': the file name with every digit a '#',
    spaces collapsed and a trailing copy suffix ' (2)' dropped."""
    name = _SPACES.sub(" ", file_name or "").strip()
    stem, ext = _split_ext(name)
    stem = _COPY_SUFFIX.sub("", stem)
    return _DIGITS.sub(lambda m: "#" * len(m.group(0)), stem) + ext


def pattern_key(pattern: Optional[str]) -> str:
    """What files of one pattern share: upper case, every run of '#' one '#'."""
    return _HASHES.sub("#", pattern_of(pattern)).upper()


def pattern_matches(pattern: Optional[str], file_name: Optional[str]) -> bool:
    return bool(file_name) and pattern_key(file_name) == pattern_key(pattern)


# -- pattern routes ----------------------------------------------------------------------------

ROUTE_GROUP = "intake_routes"
ROUTE_MAX_KEY = 128
ROUTE_MAX_VALUE = 512


@dataclass(frozen=True)
class RouteTarget:
    """A client a pattern's files are staged under: a CFG_ENABLE CLIENT_ID and its feed."""
    client_id: str
    feed: str


@dataclass(frozen=True)
class PatternRoute:
    pattern: str
    targets: tuple
    keep_default: bool
    updated_by: str = ""
    updated_at: Optional[datetime] = None

    @property
    def key(self) -> str:
        return pattern_key(self.pattern)

    @property
    def text(self) -> str:
        """'MCD2_MANKATO_CLINIC_B' / "Today's folder and MCD2_MANKATO_CLINIC_B"."""
        return ("Today's folder and " if self.keep_default else "") + \
            " and ".join(t.client_id for t in self.targets)


@dataclass(frozen=True)
class StoredRoute:
    """A route as stored: its CFG_SYSTEM_CONFIG key, the enable it is for, and the route."""
    config_key: str
    enable: str
    route: PatternRoute


def route_prefix(client: str, enable: str) -> str:
    return f"intake_route:{client.strip().upper()}:{enable.strip().upper()}:"


def route_config_key(client: str, enable: str, pattern: str) -> str:
    digest = hashlib.sha256(pattern_key(pattern).encode("utf-8")).hexdigest()[:8].lower()
    return route_prefix(client, enable) + digest


def route_serialize(route: PatternRoute) -> str:
    return json.dumps({
        "pattern": pattern_of(route.pattern),
        "targets": [{"client_id": t.client_id, "feed": t.feed} for t in route.targets],
        "keep_default": bool(route.keep_default),
    }, separators=(",", ":"), ensure_ascii=True)


def route_parse(value: Optional[str], updated_by: str = "",
                updated_at: Optional[datetime] = None) -> Optional[PatternRoute]:
    """A route row's value, or None when it is not one (or names no client)."""
    try:
        o = json.loads(value or "")
    except (ValueError, TypeError):
        return None
    if not isinstance(o, dict):
        return None
    pattern = o.get("pattern")
    if not isinstance(pattern, str) or not pattern:
        return None
    targets = []
    for t in o.get("targets") or []:
        if not isinstance(t, dict):
            continue
        cid = str(t.get("client_id") or "").strip()
        feed = str(t.get("feed") or "").strip()
        if cid and feed:
            targets.append(RouteTarget(cid, feed))
    if not targets:
        return None
    keep = o.get("keep_default") is True
    return PatternRoute(pattern, tuple(targets), keep, updated_by or "", updated_at)


def route_for(routes, file_name: Optional[str]) -> Optional[PatternRoute]:
    """The route a file name follows, or None."""
    for r in routes:
        if pattern_matches(r.pattern, file_name):
            return r
    return None


def staged_client(stage_path: Optional[str]) -> str:
    """The client folder of a STAGE_PATH ('@LANDING_STAGE/MCD2/CLIENT/ENABLE/2026_06/NAME' ->
    'CLIENT'); '' when it has none."""
    parts = [p for p in (stage_path or "").strip().lstrip("@").split("/") if p]
    return parts[2] if len(parts) >= 4 else ""


def route_missed_by(route: Optional[PatternRoute], stage_path: Optional[str]) -> Optional[str]:
    """The client a routed file was staged under when that is not one its route sends it to,
    else None (the stage upload on the server did not apply the route)."""
    staged = staged_client(stage_path)
    if route is None or route.keep_default or not staged:
        return None
    if any(t.client_id.upper() == staged.upper() for t in route.targets):
        return None
    return staged


def route_move(pattern: str, target: RouteTarget, user: str) -> PatternRoute:
    """Move: the pattern's files go to `target` only."""
    return PatternRoute(pattern_of(pattern), (target,), False, user, datetime.now())


def route_copy(existing: Optional[PatternRoute], pattern: str, target: RouteTarget,
               user: str) -> PatternRoute:
    """Copy: the pattern's files ALSO go to `target`. With no route yet they keep going where
    they go today as well."""
    if existing is None:
        return PatternRoute(pattern_of(pattern), (target,), True, user, datetime.now())
    targets = tuple(t for t in existing.targets
                    if t.client_id.upper() != target.client_id.upper()) + (target,)
    return replace(existing, targets=targets, updated_by=user, updated_at=datetime.now())


# -- enable / feed matching --------------------------------------------------------------------

_NOT_ALNUM = re.compile(r"[^A-Z0-9]")


def loose(value: Optional[str]) -> str:
    """Upper-case letters and digits only: 'Epic Ste' / 'EPIC_STE' / 'EPICSTE' -> 'EPICSTE'."""
    return _NOT_ALNUM.sub("", (value or "").upper())


def same_enable(a: Optional[str], b: Optional[str]) -> bool:
    x = loose(a)
    return len(x) > 0 and x == loose(b)


def feed_key(raw: Optional[str]) -> str:
    """The pipeline's normalize_feed_key: basename, up to the first '.', upper case, cut at the
    first '_', other punctuation '_'."""
    s = re.sub(r"^.*[/\\]", "", raw or "")
    s = re.sub(r"\..*$", "", s).upper()
    if "_" in s:
        s = s[:s.index("_")]
    return re.sub(r"[^A-Z0-9_]", "_", s).strip("_")


def canonical(value: str) -> str:
    return re.sub(r"[^A-Z0-9]+", "_", (value or "").strip().upper()).strip("_")


def related_targets(candidates, enable: str) -> List[RouteTarget]:
    """The clients the files of an enable can be staged under, from the intake client's CFG_ENABLE
    candidates [(client_id, file_type, step1_pick)]: its FILE_TYPE, else the Step 1 pick, else the
    same feed key, else the same letters and digits (the stage upload's own MatchEnable order)."""
    key = (enable or "").strip().upper()
    match = [c for c in candidates if c[1].upper() == key]
    if not match:
        match = [c for c in candidates if c[2].upper() == key]
    if not match:
        k = feed_key(key)
        match = [c for c in candidates if feed_key(c[1]) and feed_key(c[1]) == k]
    if not match:
        match = [c for c in candidates if same_enable(c[1], key) or same_enable(c[2], key)]
    out, seen = [], set()
    for cid, feed, _pick in match:
        if cid.upper() in seen:
            continue
        seen.add(cid.upper())
        out.append(RouteTarget(cid, feed))
    return out


# -- stage paths of intake files ---------------------------------------------------------------

_YM = re.compile(r"^\d{4}_\d{2}$")
_COPY_MSG = re.compile(r"Staged copy:\s*@(?:DEX\.)?LANDING_STAGE/(\S+)", re.IGNORECASE)


def is_safe_path(path: str) -> bool:
    """A path inside a stage that may be put in a quoted LIST / REMOVE location: not empty, no
    quote, backslash, semicolon or control character, no leading slash and never a parent hop."""
    return (0 < len(path) <= 1024 and not path.startswith("/") and ".." not in path
            and not any(c in "'\\;" or ord(c) < 32 or ord(c) == 127 for c in path))


def _five_part(rel: str) -> str:
    parts = rel.split("/")
    ok = (len(parts) == 5 and all(parts) and _YM.match(parts[3]) is not None
          and is_safe_path(rel))
    return rel if ok else ""


def stage_relative_path(stage_path: Optional[str]) -> str:
    """'@LANDING_STAGE/MCD2/CLIENT/ENABLE/2026_10/NAME.txt' -> 'MCD2/CLIENT/ENABLE/2026_10/NAME.txt';
    only that exact shape, '' for anything else."""
    p = (stage_path or "").strip()
    for prefix in ("@LANDING_STAGE/", "@DEX.LANDING_STAGE/"):
        if p.upper().startswith(prefix):
            return _five_part(p[len(prefix):])
    return ""


def copy_path(message: Optional[str]) -> str:
    """'Staged copy: @LANDING_STAGE/MCD2/C/F/2026_06/x.xlsx' -> 'MCD2/C/F/2026_06/x.xlsx'."""
    m = _COPY_MSG.search(message or "")
    return _five_part(m.group(1).strip()) if m else ""


CONVERTED_SUFFIX = ".converted.csv"


def with_converted_twin(path: Optional[str]) -> List[str]:
    """A staged file and its converter twin ('a.xlsx' <-> 'a.xlsx.converted.csv'): removing one
    removes the other."""
    p = (path or "").strip()
    if not p:
        return []
    if p.lower().endswith(CONVERTED_SUFFIX):
        twin = p[:-len(CONVERTED_SUFFIX)]
    else:
        twin = p + CONVERTED_SUFFIX
    return [p, twin] if twin and not twin.endswith("/") else [p]


# -- the review rows ---------------------------------------------------------------------------

ARCHIVE_EXTENSIONS = (".zip", ".gz", ".7z", ".rar", ".tar")
BAD_NAME_CHARS = '\\/:*?"<>|'


def rename_problem(original: str, corrected: str) -> Optional[str]:
    """Why a corrected file name cannot be submitted, or None. The new name becomes a real file
    name on the Windows share."""
    original = (original or "").strip()
    name = (corrected or "").strip()
    ext = ("." + original.rsplit(".", 1)[-1].lower()) if "." in original else ""
    if not name:
        return f"{original} - corrected filename is blank."
    if ext in ARCHIVE_EXTENSIONS:
        return (f"{original} is an archive, which is never loaded from the share, renamed or "
                "not. Extract it and upload the file inside through Stage files > Upload files, "
                "into this client's feed folder.")
    if name == original:
        return f"{original} has not been renamed."
    if any(c in BAD_NAME_CHARS for c in name) or name.endswith(".") or name.endswith(" "):
        return (f"{original} - '{name}' is not a valid file name (no \\ / : * ? \" < > | and no "
                "trailing dot or space).")
    return None


def revoke_target(file_status: str) -> str:
    """INPIPELINE re-enters the pipeline as NEW; an archived file comes back for re-upload."""
    return "NEW" if file_status == "INPIPELINE" else "REUPLOAD"


REVOCABLE = ("ARCHIVED", "REJECTED_ARCHIVED", "INPIPELINE")


@dataclass
class PatternRow:
    enable: str
    pattern: str
    files: list = field(default_factory=list)   # dicts: YEAR_MONTH, FILE_NAME, APPROVAL, INGESTION
    route: Optional[StoredRoute] = None
    clients: int = 0

    @property
    def count(self) -> int:
        return len(self.files)

    @property
    def pending(self) -> int:
        return sum(1 for f in self.files if f["APPROVAL"] in ("PENDING", "RENAME_REQUIRED"))

    @property
    def loaded(self) -> int:
        return sum(1 for f in self.files if f["INGESTION"] == "COMPLETED")

    @property
    def months(self) -> str:
        ms = sorted({f["YEAR_MONTH"] for f in self.files if f["YEAR_MONTH"]})
        if not ms:
            return ""
        return ms[0] if len(ms) == 1 else f"{ms[0]} to {ms[-1]}"

    @property
    def route_text(self) -> str:
        if self.route is not None:
            return self.route.route.text
        return f"Not routed ({self.clients} clients)" if self.clients > 1 else "Not routed"

    @property
    def route_by(self) -> str:
        r = self.route.route if self.route is not None else None
        if r is None or not r.updated_by:
            return ""
        when = r.updated_at.strftime(" %Y-%m-%d %H:%M") if r.updated_at else ""
        return r.updated_by + when

    @property
    def unplaced(self) -> bool:
        return self.route is None and self.clients > 1


def build_patterns(every_file, routes, related) -> List[PatternRow]:
    """One row per enable + pattern over every month; routes without files are kept so they can
    be removed. `every_file` rows are dicts with FEED_NAME, FILE_NAME, YEAR_MONTH, APPROVAL,
    INGESTION in month order."""
    groups = {}
    for f in every_file:
        k = (f["FEED_NAME"].upper(), pattern_key(f["FILE_NAME"]))
        groups.setdefault(k, []).append(f)
    rows = []
    for (enable_u, key), files in groups.items():
        route = next((r for r in routes
                      if r.enable.upper() == enable_u and r.route.key == key), None)
        feed = files[0]["FEED_NAME"]
        rows.append(PatternRow(feed, pattern_of(files[-1]["FILE_NAME"]), files, route,
                               len(related.get(feed.upper(), []))))
    for r in routes:
        if not any(x.route is r for x in rows):
            rows.append(PatternRow(r.enable, r.route.pattern, [], r,
                                   len(related.get(r.enable.upper(), []))))
    rows.sort(key=lambda r: (r.enable.upper(), -r.count))
    return rows
