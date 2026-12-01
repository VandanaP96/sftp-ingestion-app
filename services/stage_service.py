"""
services/stage_service.py
Stage files: the intake stages (LANDING, ARCHIVE, FAILED, QUARANTINE) read with LIST, removal with
REMOVE, upload into LANDING_STAGE and download from it, and the published Normalized clients
workbook. The same rules as the Meduit MDM desktop app (Data/Modules/StageBrowserService.cs):
only the four intake stages are ever touched, every path is checked before it is put into a
statement, and every removal is checked with a second LIST, so what the page says was removed is
what Snowflake no longer holds.

A stage location cannot be a bind parameter, so the (checked) path is quoted into the statement:
utils.intake_rules.is_safe_path refuses quotes, backslashes, semicolons, control characters and
parent hops first.
"""

import io
from datetime import date
from typing import Dict, List, Optional, Tuple

import pandas as pd

from utils import config
from utils.intake_rules import is_safe_path, with_converted_twin
from utils.session import get_session
from utils.stage_rules import (BROWSABLE, UPLOAD_STAGE, StageEntry, UploadPlan, exact_pattern,
                               is_year_month, level, normalize_folder, parse_last_modified,
                               relative_path, upload_problem, name_date)

session = get_session()
DB = config.fq()

REPORT_FOLDER = "APP_RELEASE_STAGE/reports/"
CLIENT_MATCH_FILE = "client_enable_match.xlsx"
REPORT_MAX_BYTES = 20 << 20


def _check(stage: str, path: Optional[str]) -> None:
    if stage not in BROWSABLE:
        raise ValueError("Only LANDING_STAGE, ARCHIVE_STAGE, FAILED_STAGE and QUARANTINE_STAGE "
                         "can be browsed here.")
    if path is not None and not is_safe_path(path):
        raise ValueError("The stage path failed the check and was not used.")


def _location(stage: str, path: str) -> str:
    return f"@{DB}.{stage}" + (f"/{path}" if path else "")


def _list_raw(location: str, pattern: Optional[str] = None):
    q = f"LIST '{location}'" + (f" PATTERN = '{pattern}'" if pattern else "")
    return session.sql(q).collect()


def stages() -> List[Tuple[str, str, bool]]:
    """[(stage, comment, exists)] for the four intake stages, in their fixed order."""
    found = {}
    for r in session.sql(f"SHOW STAGES IN SCHEMA {DB}").collect():
        d = r.as_dict()
        found[str(d.get("name", "")).upper()] = str(d.get("comment") or "")
    return [(s, found.get(s, ""), s in found) for s in BROWSABLE]


def list_stage(stage: str, folder: str = "", pattern: Optional[str] = None) -> List[StageEntry]:
    """Every file at or below `folder` ('' for the whole stage), as paths inside the stage."""
    _check(stage, folder or None)
    out = []
    for r in _list_raw(_location(stage, folder), pattern):
        d = r.as_dict()
        path = relative_path(str(d.get("name", "")), stage)
        if path and not path.endswith("/"):
            out.append(StageEntry(path, int(d.get("size") or 0),
                                  parse_last_modified(d.get("last_modified"))))
    return out


def remove_file(stage: str, path: str) -> bool:
    """Removes ONE file. REMOVE works by prefix, so when other files start with the same path the
    remove is narrowed to the exact name with a PATTERN, tried first with LIST: unless it finds
    exactly this one file nothing is removed. Afterwards the location is listed again: the file
    must be gone and every other file still there. False when the file was already gone."""
    _check(stage, path)
    if path.endswith("/"):
        raise ValueError("A folder is removed with remove_folder.")
    before = list_stage(stage, path)
    if not any(e.path == path for e in before):
        return False
    others = {e.path for e in before if e.path != path}
    pattern = None
    if others:
        pattern = exact_pattern(path)
        matched = list_stage(stage, path, pattern)
        if len(matched) != 1 or matched[0].path != path:
            raise RuntimeError(f"Other files start with the same name and the exact-name match "
                               f"found {len(matched)} file(s) instead of 1, so nothing was removed. "
                               "Remove it in Snowsight.")
    q = f"REMOVE '{_location(stage, path)}'" + (f" PATTERN = '{pattern}'" if pattern else "")
    session.sql(q).collect()
    after = list_stage(stage, path)
    if any(e.path == path for e in after):
        raise RuntimeError("Snowflake still lists the file after the remove; nothing else was touched.")
    if not all(any(e.path == o for e in after) for o in others):
        raise RuntimeError("The remove reached more than the one file. Check the stage in Snowsight.")
    return True


def remove_folder(stage: str, folder: str) -> int:
    """Removes a folder and everything below it ('MCD1/'), then lists it again: it must be empty.
    Returns the number of files removed."""
    _check(stage, folder)
    if not folder.endswith("/"):
        raise ValueError("A folder path ends with a slash.")
    before = list_stage(stage, folder)
    if not before:
        return 0
    session.sql(f"REMOVE '{_location(stage, folder)}'").collect()
    after = list_stage(stage, folder)
    if after:
        raise RuntimeError(f"{len(after)} file(s) are still listed in the folder after the remove "
                           "(possibly new arrivals). Refresh and try again.")
    return len(before)


def find_with_twin(stage_names, path: str) -> List[Tuple[str, str]]:
    """Every copy of `path` and of its converter twin in the stages: what a revoke removes, so an
    Excel upload never leaves its .converted.csv behind. [(stage, path)]"""
    found = []
    for p in with_converted_twin(path):
        if not p or p.endswith("/") or not is_safe_path(p):
            continue
        for stage in stage_names:
            try:
                if any(e.path == p for e in list_stage(stage, p)):
                    found.append((stage, p))
            except Exception:  # noqa: BLE001 - a stage that cannot be listed is skipped
                continue
    return found


def download(stage: str, path: str) -> Optional[bytes]:
    """One file of LANDING_STAGE, in memory, for the browser's download; None when it is gone."""
    _check(stage, path)
    if stage != UPLOAD_STAGE or path.endswith("/"):
        raise ValueError("Only a LANDING_STAGE file can be downloaded here.")
    if not any(e.path == path for e in list_stage(stage, path)):
        return None
    with session.file.get_stream(_location(stage, path)) as s:
        return s.read()


def enable_folders() -> pd.DataFrame:
    """Every enable folder an upload can go to: service line, client, enable (FILE_TYPE)."""
    df = session.sql(f"""
        SELECT UPPER(TRIM(SERVICE_LINE)) AS SL, UPPER(TRIM(CLIENT_ID)) AS CID,
               UPPER(TRIM(FILE_TYPE)) AS FT, COALESCE(MAX(ENABLE_NAME), '') AS EN,
               BOOLOR_AGG(COALESCE(IS_ACTIVE, TRUE)) AS ACT
        FROM   {DB}.CFG_ENABLE
        WHERE  COALESCE(TRIM(SERVICE_LINE), '') <> '' AND COALESCE(TRIM(CLIENT_ID), '') <> ''
          AND  COALESCE(TRIM(FILE_TYPE), '') <> ''
        GROUP  BY 1, 2, 3 ORDER BY 1, 2, 3
    """).to_pandas()
    if df.empty:
        return df
    keep = [normalize_folder(f"{r.SL}/{r.CID}/{r.FT}")[0] is not None for r in df.itertuples()]
    return df[keep].reset_index(drop=True)


def month_folders(enable_folder: str) -> List[str]:
    """The year_month folders already under an enable folder of LANDING_STAGE, newest first."""
    entries = list_stage(UPLOAD_STAGE, enable_folder)
    names = [r.name for r in level(entries, enable_folder) if r.is_folder and is_year_month(r.name)]
    return sorted(names, reverse=True)


def registered(client: str, enable: str) -> Tuple[bool, bool]:
    """Whether the upload path's client is in CFG_CLIENT and its enable one of the client's feeds
    (CFG_ENABLE.FILE_TYPE). Only to warn: the upload goes ahead."""
    c = session.sql(f"SELECT COUNT(*) AS N FROM {DB}.CFG_CLIENT WHERE UPPER(TRIM(CLIENT_ID)) = ?",
                    params=[client.upper()]).collect()
    e = session.sql(f"SELECT COUNT(*) AS N FROM {DB}.CFG_ENABLE WHERE UPPER(TRIM(CLIENT_ID)) = ? "
                    "AND UPPER(TRIM(FILE_TYPE)) = ?", params=[client.upper(), enable.upper()]).collect()
    return (bool(c) and int(c[0][0]) > 0, bool(e) and int(e[0][0]) > 0)


def file_names(folder: str) -> set:
    """The names of the files directly inside a LANDING_STAGE folder (to warn before replacing)."""
    return {r.name for r in level(list_stage(UPLOAD_STAGE, folder), folder) if not r.is_folder}


def upload(plan: UploadPlan, original_name: str, data: bytes, today: date) -> str:
    """Puts one file into LANDING_STAGE under the folder and name of `plan` (the file normalizer's
    naming), replacing a file of the same name, then lists it back: it must be there with its
    size (an encrypted stage may report up to 16 bytes more). Returns the path inside the stage."""
    folder_ok = normalize_folder(plan.folder)[0] == plan.folder and plan.folder.endswith("/")
    if not folder_ok or not plan.file_name or "/" in plan.file_name or not is_safe_path(plan.path):
        raise ValueError("The upload folder or name failed the check and was not used.")
    problem = upload_problem(len(data))
    if problem:
        raise ValueError(f"{original_name} cannot be uploaded: {problem}.")
    if name_date(original_name, today) is None:
        raise ValueError(f"{original_name} cannot be uploaded: there is no date in its name.")
    session.file.put_stream(io.BytesIO(data), _location(UPLOAD_STAGE, plan.path),
                            auto_compress=False, overwrite=True)
    staged = next((e for e in list_stage(UPLOAD_STAGE, plan.path) if e.path == plan.path), None)
    if staged is None or staged.size < len(data) or staged.size - len(data) > 16:
        raise RuntimeError(f"{plan.file_name} is not listed in LANDING_STAGE with its size after "
                           "the upload. Upload it again.")
    return plan.path


def workbook_stamp() -> Optional[str]:
    """When the Normalized clients workbook was last published here (LIST, metadata only), or
    None when it never was."""
    for r in session.sql(f"LIST '@{DB}.{REPORT_FOLDER}'").collect():
        d = r.as_dict()
        if str(d.get("name", "")).lower().endswith("/" + CLIENT_MATCH_FILE):
            return str(d.get("last_modified") or "")
    return None


def workbook_bytes() -> Optional[bytes]:
    if workbook_stamp() is None:
        return None
    with session.file.get_stream(f"@{DB}.{REPORT_FOLDER}{CLIENT_MATCH_FILE}") as s:
        data = s.read()
    return data if len(data) <= REPORT_MAX_BYTES else None


def stage_summary(stage_names) -> Dict[str, Tuple[int, int, object]]:
    """{stage: (files, bytes, newest)} - the top level of Stage files."""
    out = {}
    for s in stage_names:
        entries = list_stage(s, "")
        newest = max((e.modified for e in entries if e.modified), default=None)
        out[s] = (len(entries), sum(e.size for e in entries), newest)
    return out
