"""
utils/stage_rules.py
Stage files rules shared with the Meduit MDM desktop app (File Intake > Stage files), ported 1:1:
the intake stages the page may list and remove from, LIST rows to folder levels, sizes and ages,
the exact-name REMOVE pattern, the upload path, and the file normalizer's naming of an uploaded
file ({ENABLE}_{cleaned name}_{business date yyyyMMdd}{ext}) with its date rules. Pure functions
only, no Snowflake and no Streamlit.
"""

import os
import re
from dataclasses import dataclass
from datetime import date, datetime, timezone
from email.utils import parsedate_to_datetime
from typing import List, Optional, Tuple



# -- the stages --------------------------------------------------------------------------------

BROWSABLE = ("LANDING_STAGE", "ARCHIVE_STAGE", "FAILED_STAGE", "QUARANTINE_STAGE")
LIVE_STAGES = ("LANDING_STAGE", "QUARANTINE_STAGE")
UPLOAD_STAGE = "LANDING_STAGE"
MAX_UPLOAD_BYTES = 1 << 30
KNOWN_SYSTEMS = ("MCD1", "MCD2", "MCD3", "AFACS")


@dataclass(frozen=True)
class StageEntry:
    path: str
    size: int
    modified: Optional[datetime]


@dataclass(frozen=True)
class StageRow:
    name: str
    path: str
    is_folder: bool
    size: int
    modified: Optional[datetime]
    files: int


def relative_path(listed_name: str, stage: str) -> str:
    """LIST names a file 'landing_stage/MCD1/file.txt': the path inside the stage follows the
    stage name."""
    name = (listed_name or "").strip().lstrip("/")
    prefix = stage.strip() + "/"
    return name[len(prefix):] if name.upper().startswith(prefix.upper()) else name


def parse_last_modified(text: Optional[str]) -> Optional[datetime]:
    """LIST's last_modified 'Thu, 22 Oct 2026 13:30:22 GMT' as an aware UTC datetime."""
    if not text or not str(text).strip():
        return None
    try:
        d = parsedate_to_datetime(str(text).strip())
    except (TypeError, ValueError):
        return None
    return d if d.tzinfo else d.replace(tzinfo=timezone.utc)


def level(entries, folder: str) -> List[StageRow]:
    """The rows directly inside `folder` ('' for the stage root, else 'MCD1/'): each sub-folder
    once with the size, newest change and number of files below it, then the files here."""
    rows, folders = [], {}
    for e in entries:
        if not e.path.startswith(folder) or len(e.path) == len(folder):
            continue
        rest = e.path[len(folder):]
        if "/" not in rest:
            rows.append(StageRow(rest, e.path, False, e.size, e.modified, 1))
            continue
        name = rest[:rest.index("/")]
        size, latest, n = folders.get(name, (0, None, 0))
        if latest is None or (e.modified is not None and e.modified > latest):
            latest = e.modified or latest
        folders[name] = (size + e.size, latest, n + 1)
    folder_rows = [StageRow(k, folder + k + "/", True, v[0], v[1], v[2]) for k, v in folders.items()]
    return sorted(folder_rows, key=lambda r: r.name.upper()) + \
        sorted(rows, key=lambda r: r.name.upper())


def format_size(size: int) -> str:
    """'60.9MB', '201.5KB', '1.0GB', '512B' (as Snowsight shows them)."""
    units = ["B", "KB", "MB", "GB", "TB"]
    value, unit = float(max(0, size or 0)), 0
    while value >= 1024 and unit < len(units) - 1:
        value /= 1024
        unit += 1
    return f"{int(size or 0)}B" if unit == 0 else f"{value:.1f}{units[unit]}"


def ago(when: Optional[datetime], now: Optional[datetime] = None) -> str:
    if when is None:
        return ""
    now = now or datetime.now(timezone.utc)
    secs = (now - when).total_seconds()

    def n(v, unit):
        return f"1 {unit} ago" if v == 1 else f"{v} {unit}s ago"

    if secs < 60:
        return "just now"
    if secs < 3600:
        return n(int(secs // 60), "minute")
    if secs < 86400:
        return n(int(secs // 3600), "hour")
    days = secs / 86400
    if days < 30:
        return n(int(days), "day")
    if days < 365:
        return n(int(days // 30), "month")
    return n(int(days // 365), "year")


def exact_pattern(path: str) -> str:
    """REMOVE takes a path PREFIX ('a.txt' also removes 'a.txt.bak'): a PATTERN that matches only
    this file, written for a SQL string literal (each regex escape's backslash doubled)."""
    out = ["^(.*/)?"]
    for c in path:
        if c in ".^$*+?()[]{}|\\":
            out.append("\\\\")
        out.append(c)
    out.append("$")
    return "".join(out)


def normalize_folder(text: Optional[str]) -> Tuple[Optional[str], str]:
    """'MCD1 / MCD1_AHS / 2026_10' (either slash) -> ('MCD1/MCD1_AHS/2026_10/', ''), '' for the
    root; (None, why) when a part is not a plain folder name."""
    parts = [p.strip() for p in re.split(r"[/\\]", text or "") if p.strip()]
    for p in parts:
        if not p.strip(".") or not all((c.isascii() and c.isalnum()) or c in "_.-" for c in p):
            return None, (f'"{p}" cannot be a folder name here: use letters, digits, underscore, '
                          "dot or hyphen.")
    folder = "/".join(parts) + "/" if parts else ""
    if len(folder) > 512:
        return None, "The path is too long."
    return folder, ""


def depth(folder: str) -> int:
    return len([p for p in folder.split("/") if p])


def upload_problem(size: int) -> Optional[str]:
    if size > MAX_UPLOAD_BYTES:
        return f"it is larger than {format_size(MAX_UPLOAD_BYTES)}"
    return "it is empty" if size == 0 else None


# -- .NET-style exact date parsing -------------------------------------------------------------

_MONTHS = ["JANUARY", "FEBRUARY", "MARCH", "APRIL", "MAY", "JUNE", "JULY", "AUGUST", "SEPTEMBER",
           "OCTOBER", "NOVEMBER", "DECEMBER"]
_FMT_CACHE = {}


def _fmt_regex(fmt: str):
    """A .NET custom date format ('yyyy-M-d', 'dd MMM yy') as an anchored regex with named parts."""
    if fmt in _FMT_CACHE:
        return _FMT_CACHE[fmt]
    out, i = [], 0
    tokens = [("yyyy", r"(?P<y4>\d{4})"), ("MMMM", r"(?P<mfull>[A-Za-z]+)"),
              ("MMM", r"(?P<mabbr>[A-Za-z]{3})"), ("yy", r"(?P<y2>\d{2})"),
              ("MM", r"(?P<m>\d{2})"), ("dd", r"(?P<d>\d{2})"), ("M", r"(?P<m>\d{1,2})"),
              ("d", r"(?P<d>\d{1,2})")]
    while i < len(fmt):
        for tok, rx in tokens:
            if fmt.startswith(tok, i):
                out.append(rx)
                i += len(tok)
                break
        else:
            out.append(re.escape(fmt[i]))
            i += 1
    rx = re.compile("^" + "".join(out) + "$", re.IGNORECASE)
    _FMT_CACHE[fmt] = rx
    return rx


def parse_exact(value: str, formats) -> Optional[date]:
    """DateTime.TryParseExact(value, formats, InvariantCulture): the first format that reads the
    whole value as a real date (two-digit years: 00-49 -> 20xx, 50-99 -> 19xx)."""
    for fmt in formats:
        m = _fmt_regex(fmt).match(value)
        if not m:
            continue
        g = m.groupdict()
        if g.get("y4"):
            year = int(g["y4"])
        elif g.get("y2"):
            yy = int(g["y2"])
            year = 2000 + yy if yy <= 49 else 1900 + yy
        else:
            continue
        if g.get("mfull"):
            name = g["mfull"].upper()
            if name not in _MONTHS:
                continue
            month = _MONTHS.index(name) + 1
        elif g.get("mabbr"):
            abbr = [n[:3] for n in _MONTHS]
            if g["mabbr"].upper() not in abbr:
                continue
            month = abbr.index(g["mabbr"].upper()) + 1
        else:
            month = int(g["m"])
        day = int(g["d"]) if g.get("d") else 1
        try:
            return date(year, month, day)
        except ValueError:
            continue
    return None


# -- the normalizer's date validator (FileNameDate / DatePatternValidator) ---------------------

_MON = "(?:JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)"
_MONTH = "(?:JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER)"
_B = "(?<![A-Za-z0-9])"
_E = "(?![A-Za-z0-9])"
_VALIDATOR_PATTERNS = [re.compile(_B + p + _E, re.IGNORECASE) for p in [
    r"\d{4}-\d{2}-\d{2}", r"\d{4}_\d{2}_\d{2}", r"\d{4}/\d{2}/\d{2}",
    r"\d{2}-\d{2}-\d{4}", r"\d{2}/\d{2}/\d{4}", r"\d{2}\.\d{2}\.\d{4}", r"\d{2}_\d{2}_\d{4}",
    r"\d{2}-\d{2}-\d{2}", r"\d{2}/\d{2}/\d{2}", r"\d{2}\.\d{2}\.\d{2}", r"\d{2}_\d{2}_\d{2}",
    r"\d{1}-\d{1}-\d{4}", r"\d{1}/\d{1}/\d{4}", r"\d{1}\.\d{1}\.\d{4}",
    r"\d{1}-\d{1}-\d{2}", r"\d{1}/\d{1}/\d{2}", r"\d{1}\.\d{1}\.\d{2}",
    r"\d{1}-\d{2}-\d{2}", r"\d{1}/\d{2}/\d{2}", r"\d{1}\.\d{2}\.\d{2}", r"\d{1}_\d{2}_\d{2}",
    r"\d{1}-\d{2}-\d{4}", r"\d{1}/\d{2}/\d{4}", r"\d{1}\.\d{2}\.\d{4}", r"\d{1}_\d{2}_\d{4}",
    r"\d{1,2} \d{1,2} \d{4}", r"\d{1,2} \d{1,2} \d{2}",
    r"\d{4}-\d{4}",
    r"\d{2}-\d{4}", r"\d{2}\.\d{4}", r"\d{2}_\d{4}", r"\d{2}/\d{4}",
    r"\d{8}_\d{4}", r"\d{8}_\d{6}", r"\d{4}_\d{2}_\d{2}_\d{6}", r"\d{4}-\d{2}-\d{2}-\d{6}",
    r"\d{2}_\d{2}_\d{2}_\d{2}_\d{2}_\d{2}", r"\d{14}",
    _MON + r"\d{4}", _MONTH + r"\d{4}", _MON + r"\s+\d{4}", _MONTH + r"\s+\d{4}",
    r"\d{4}" + _MON + r"\d{2}", r"\d{4}" + _MONTH + r"\d{2}",
    _MON + r"\d{2}\d{4}", _MONTH + r"\d{2}\d{4}",
    r"\d{2}" + _MON + r"\d{4}", r"\d{2}" + _MONTH + r"\d{4}",
    _MON + r"-\d{2}-\d{4}", _MONTH + r"-\d{2}-\d{4}",
    r"\d{4}\." + _MON + r"\.\d{2}", r"\d{4}_" + _MON + r"_\d{2}",
]]
_VALIDATOR_FORMATS = [
    "yyyyMMdd", "MMddyyyy", "MMddyy", "yyyy-MM-dd", "yyyy_MM_dd", "yyyy/MM/dd", "yyyy-MMdd",
    "MM-dd-yyyy", "MM/dd/yyyy", "MM_dd_yyyy", "MM.dd.yyyy", "M-d-yyyy", "M/d/yyyy", "M.d.yyyy",
    "M_d_yyyy", "M-d-yy", "M/d/yy", "M.d.yy", "M_d_yy", "M d yyyy", "M d yy",
    "M-yyyy", "M/yyyy", "M.yyyy", "M_yyyy",
]
_MONTH_NAME = re.compile(
    "JANUARY|FEBRUARY|MARCH|APRIL|MAY|JUNE|JULY|AUGUST|SEPTEMBER|OCTOBER|NOVEMBER|DECEMBER|"
    "JAN|FEB|MAR|APR|JUN|JUL|AUG|SEPT|SEP|OCT|NOV|DEC", re.IGNORECASE)
_ABBR = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"]


def _sane(year: int, lo: int, hi: int) -> bool:
    return lo <= year <= hi


def _month_name_date(value: str) -> date:
    name = _MONTH_NAME.search(value).group(0).upper()
    month = next(i for i, m in enumerate(_ABBR) if name.startswith(m)) + 1
    groups = re.findall(r"\d+", value)
    day = 1
    if len(groups) == 1 and len(groups[0]) == 6:
        day, year = int(groups[0][:2]), int(groups[0][2:])
    else:
        year = int(next(g for g in groups if len(g) == 4))
        two = next((g for g in groups if len(g) == 2), None)
        if two is not None:
            day = int(two)
    try:
        return date(year, month, day)
    except ValueError:
        return date(year, month, 1)


def _numeric_run(file_name: str, min_year: int, max_year: int, wide_max: int) -> Optional[date]:
    for digits in re.findall(r"\d+", file_name):
        if len(digits) > 20:
            continue

        def sane_for(year, exact):
            return _sane(year, 2000, wide_max) if exact else _sane(year, min_year, max_year)

        if len(digits) >= 8:
            for off in range(len(digits) - 7):
                d = parse_exact(digits[off:off + 8], ["yyyyMMdd", "MMddyyyy"])
                if d and sane_for(d.year, len(digits) == 8):
                    return d
        if 6 <= len(digits) <= 8:
            for off in range(len(digits) - 5):
                d = parse_exact(digits[off:off + 6], ["MMddyy", "yyMMdd"])
                if d and sane_for(d.year, len(digits) == 6):
                    return d
        if 5 <= len(digits) <= 7:
            for off in range(len(digits) - 4):
                d = parse_exact("0" + digits[off:off + 5], ["MMddyy"])
                if d and sane_for(d.year, len(digits) == 5):
                    return d
    return None


def validator_date(file_name: str, today: date) -> Optional[date]:
    """The date the file normalizer accepts in this file name, or None (it would quarantine it
    as 'Date pattern not found')."""
    if not file_name or not file_name.strip() or not any(c.isdigit() for c in file_name):
        return None
    wide_max = today.year + 1
    run = _numeric_run(file_name, today.year - 1, today.year + 2, wide_max)
    if run is not None:
        return run
    for rx in _VALIDATOR_PATTERNS:
        for m in rx.finditer(file_name):
            value = m.group(0)
            d = parse_exact(value, _VALIDATOR_FORMATS)
            if d is not None:
                if not _sane(d.year, 2000, wide_max):
                    continue
                return d
            if re.search("[A-Za-z]", value):
                y = re.search(r"\d{4}", value)
                if y and not _sane(int(y.group(0)), 2000, wide_max):
                    continue
                return _month_name_date(value)
    return None


# -- the normalizer's naming of a staged file (StageFileNaming) --------------------------------

def business_date(file_name: str) -> Optional[date]:
    """ExtractBestDate without its fallback: the first date in the file name, by pattern order."""
    dates = []

    def add(pattern, formats, normalize):
        for m in re.finditer(pattern, file_name, re.IGNORECASE):
            v = m.group(0).replace("_", "-").replace(".", "-") if normalize else m.group(0)
            d = parse_exact(v, formats)
            if d is not None:
                dates.append(d)

    add(r"(?<!\d)(20\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(?!\d)", ["yyyyMMdd"], False)
    add(r"(?<!\d)(20\d{2})[-_.](0?[1-9]|1[0-2])[-_.](0?[1-9]|[12]\d|3[01])(?!\d)", ["yyyy-M-d"], True)
    add(r"(?<!\d)(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(20\d{2})(?!\d)", ["MMddyyyy"], False)
    add(r"(?<!\d)(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(\d{2})(?!\d)", ["MMddyy"], False)
    for m in re.finditer(r"(?<!\d)(0?[1-9]|[12]\d|3[01])[-_. ](Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|"
                         r"Oct|Nov|Dec)[-_. ](\d{2}|\d{4})(?!\d)", file_name, re.IGNORECASE):
        d = parse_exact(re.sub(r"[-_.]+", " ", m.group(0)),
                        ["d MMM yy", "dd MMM yy", "d MMM yyyy", "dd MMM yyyy"])
        if d is not None:
            dates.append(d)
    for m in re.finditer(r"(January|February|March|April|May|June|July|August|September|October|"
                         r"November|December|Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)"
                         r"[-_ ]?(20\d{2}|\d{2})", file_name, re.IGNORECASE):
        d = parse_exact("01 " + re.sub(r"[-_]+", " ", m.group(0)),
                        ["dd MMM yyyy", "dd MMM yy", "dd MMMM yyyy"])
        if d is not None:
            dates.append(d)
    return dates[0] if dates else None


def name_date(file_name: str, today: date) -> Optional[date]:
    """The business date a file name carries, or None: then the file is not uploaded."""
    best = business_date(file_name)
    if best is not None and (best.year < 2000 or best.year > today.year + 1):
        best = None
    return best or validator_date(file_name, today)


def clean(value: Optional[str]) -> str:
    if not value or not value.strip():
        return ""
    return re.sub("_+", "_", re.sub("[^A-Za-z0-9]+", "_", value)).strip("_")


def strip_prefix(file_name: str, prefix: str) -> str:
    if not file_name or not file_name.strip() or not prefix or not prefix.strip():
        return file_name
    file_name, prefix = clean(file_name), clean(prefix)
    while True:
        if file_name.upper().startswith(prefix.upper() + "_"):
            return file_name[len(prefix) + 1:]
        m = re.match(r"^(.*)_\d+$", prefix)
        if not m:
            break
        prefix = m.group(1)
    return file_name


def stage_file_name(local_name: str, system: str, client: str, enable: str, when: date) -> str:
    """BuildMappedStageFileName: {ENABLE}_{cleaned name}_{yyyyMMdd}{extension}."""
    stem, ext = os.path.splitext(local_name)
    cleaned = clean(stem)
    leading = [client[client.index("_") + 1:] if "_" in client else client, client]
    if client.upper().startswith(system.upper() + "_"):
        leading.append(client[len(system) + 1:])
    leading.append(enable)
    for _ in range(5):
        before = cleaned
        for token in leading:
            cleaned = strip_prefix(cleaned, token)
        if cleaned == before:
            break
    parts = [enable.strip()] + ([cleaned] if cleaned else []) + [when.strftime("%Y%m%d")]
    ext = "".join(c for c in ext if (c.isascii() and c.isalnum()) or c == ".")
    return "_".join(parts) + ext


@dataclass(frozen=True)
class UploadPath:
    system: str
    client: str
    enable: str
    year_month: Optional[str]

    @property
    def enable_folder(self) -> str:
        return f"{self.system}/{self.client}/{self.enable}/"


@dataclass(frozen=True)
class UploadPlan:
    folder: str
    file_name: str
    business_date: date

    @property
    def path(self) -> str:
        return self.folder + self.file_name


_YEAR_MONTH = re.compile(r"^\d{4}_(0[1-9]|1[0-2])$")


def is_year_month(name: Optional[str]) -> bool:
    return bool(name) and _YEAR_MONTH.match(name) is not None


def parse_upload_path(text: Optional[str]) -> Tuple[Optional[UploadPath], str]:
    folder, error = normalize_folder(text)
    if folder is None:
        return None, error
    parts = [p.upper() for p in folder.split("/") if p]
    if len(parts) < 3:
        return None, ("Give the service line, client and enable folders: service line / client / "
                      "enable / year_month, for example MCD2 / MCD2_VALLEY_HOPE_ASSOCIATION / "
                      "VALHNBP / 2026_10 (the year_month may be left out).")
    if len(parts) > 4:
        return None, "Files go directly into the year_month folder: service line / client / enable / year_month."
    if len(parts) == 4 and not is_year_month(parts[3]):
        return None, (f'"{parts[3]}" is not a year_month folder: the fourth folder is the year and '
                      "month, for example 2026_10.")
    return UploadPath(parts[0], parts[1], parts[2], parts[3] if len(parts) == 4 else None), ""


def upload_plan(path: UploadPath, local_name: str, today: date) -> Optional[UploadPlan]:
    when = name_date(local_name, today)
    if when is None:
        return None
    ym = path.year_month or when.strftime("%Y_%m")
    return UploadPlan(path.enable_folder + ym + "/",
                      stage_file_name(local_name, path.system, path.client, path.enable, when), when)
