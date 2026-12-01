"""
services/snowflake_service.py
Every File review read and write (schema v2, the 3-status model), the same statements the Meduit
MDM desktop app's File Intake runs (Data/Modules/FileIntakeService.cs, IntakeRouteService.cs), so
both screens store byte-identical values.

Values are BOUND (qmark `?` parameters), never interpolated; only the DB.SCHEMA prefix from
utils.config is put into the text. Each action - the file update, the folder and header counters
and its activity rows - runs as ONE transaction, so a failure leaves nothing half done.
Database / schema come from utils.config - never hardcoded here. See .env.example.
"""

import json
from typing import Dict, Iterable, List, Optional, Sequence, Tuple

import pandas as pd

from utils import config
from utils.intake_rules import (ROUTE_GROUP, ROUTE_MAX_KEY, ROUTE_MAX_VALUE, PatternRoute,
                                StoredRoute, copy_path, route_config_key, route_parse,
                                route_serialize)
from utils.session import get_session

session = get_session()

# Fully-qualified schema prefix, e.g. "MEDUIT_MDM.DEX" - every statement below uses {DB}.<TABLE>.
DB = config.fq()

PROCESS = "STREAMLIT"
TABLES = ("FILE_BATCH_HEADER", "FILE_BATCH_FOLDER", "FILE_BATCH_DETAIL", "FILE_ACTIVITY_LOG")


def _plain(v):
    """pandas / numpy scalars as plain Python values a bind accepts."""
    if v is None:
        return None
    if hasattr(v, "item"):
        try:
            return v.item()
        except (ValueError, AttributeError):
            pass
    return v


def sql(query: str, params: Optional[Sequence] = None) -> pd.DataFrame:
    p = [_plain(x) for x in params] if params else None
    return session.sql(query, params=p).to_pandas()


def rows(query: str, params: Optional[Sequence] = None):
    p = [_plain(x) for x in params] if params else None
    return session.sql(query, params=p).collect()


def in_list(n: int) -> str:
    return ", ".join(["?"] * n)


def run_in_transaction(statements: Iterable[Tuple[str, Sequence]]) -> None:
    """All statements or none (BEGIN / COMMIT, ROLLBACK on the first failure). Should the session
    ever refuse BEGIN, the statements run one by one, as the earlier version of this app did."""
    statements = list(statements)
    try:
        session.sql("BEGIN").collect()
    except Exception:  # noqa: BLE001 - no explicit transaction here: autocommit, in order
        for query, params in statements:
            p = [_plain(x) for x in params] if params else None
            session.sql(query, params=p).collect()
        return
    try:
        for query, params in statements:
            p = [_plain(x) for x in params] if params else None
            session.sql(query, params=p).collect()
        session.sql("COMMIT").collect()
    except Exception:
        try:
            session.sql("ROLLBACK").collect()
        except Exception:  # noqa: BLE001 - the original error is what matters
            pass
        raise


# -- reads -------------------------------------------------------------------------------------

def missing_tables() -> List[str]:
    """The intake tables this database is missing (an empty list when it has them all)."""
    df = sql(f"SELECT TABLE_NAME FROM {config.database()}.INFORMATION_SCHEMA.TABLES "
             f"WHERE TABLE_SCHEMA = ? AND TABLE_NAME IN ({in_list(len(TABLES))})",
             [config.schema(), *TABLES])
    present = {str(t).upper() for t in df["TABLE_NAME"]} if not df.empty else set()
    return [t for t in TABLES if t not in present]


def get_clients() -> pd.DataFrame:
    """Intake clients an enable names: CFG_ENABLE.CLIENT_NAME (the SFTP client name) or CLIENT_ID
    matches the header's CLIENT_ID. PIPELINE_IDS = the pipeline CLIENT_IDs of those enables."""
    return sql(f"""
        SELECT h.HEADER_ID, h.CLIENT_ID, h.CLIENT_CODE, h.CLIENT_NAME,
               LISTAGG(DISTINCT e.CLIENT_ID, '|') AS PIPELINE_IDS
        FROM   {DB}.FILE_BATCH_HEADER h
        INNER JOIN {DB}.CFG_ENABLE e
               ON UPPER(TRIM(e.CLIENT_NAME)) = UPPER(TRIM(h.CLIENT_ID))
               OR UPPER(TRIM(e.CLIENT_ID))   = UPPER(TRIM(h.CLIENT_ID))
        WHERE  h.ACTIVE_FLAG = 'Y'
        GROUP  BY h.HEADER_ID, h.CLIENT_ID, h.CLIENT_CODE, h.CLIENT_NAME
        ORDER  BY h.CLIENT_NAME
    """)


def completed_clients(pipeline_ids: Iterable[str]) -> set:
    """Which of these pipeline CLIENT_IDs have a COMPLETE load (upper case)."""
    ids = sorted({str(i).strip().upper() for i in pipeline_ids if str(i or "").strip()})
    if not ids:
        return set()
    df = sql(f"SELECT DISTINCT UPPER(CLIENT_ID) AS C FROM {DB}.CTL_LANDING_LOAD "
             f"WHERE UPPER(CLIENT_ID) IN ({in_list(len(ids))}) AND STATUS = 'COMPLETE'", ids)
    return {str(c).upper() for c in df["C"]} if not df.empty else set()


def stage_upload_applies_routes() -> bool:
    """True once the stage upload service has placed any file by a pattern route (STAGE_ROUTE)."""
    df = sql(f"SELECT 1 AS X FROM {DB}.FILE_ACTIVITY_LOG WHERE ACTIVITY_TYPE = 'STAGE_ROUTE' "
             "AND ACTIVITY_STATUS = 'SUCCESS' LIMIT 1")
    return not df.empty


def get_year_months(header_id: int) -> List[str]:
    df = sql(f"""
        SELECT DISTINCT YEAR_MONTH FROM {DB}.FILE_BATCH_FOLDER
        WHERE  HEADER_ID = ? AND FOLDER_LEVEL = 'YEAR_MONTH' AND ACTIVE_FLAG = 'Y'
          AND  YEAR_MONTH IS NOT NULL
        ORDER  BY YEAR_MONTH DESC
    """, [header_id])
    return [str(x) for x in df["YEAR_MONTH"]] if not df.empty else []


def get_folders(header_id: int, year_month: str) -> pd.DataFrame:
    """All FOLDER_IDs (one per enable) for a client + year-month."""
    return sql(f"""
        SELECT f.FOLDER_ID, f.FEED_NAME, f.FOLDER_PATH, f.FOLDER_STATUS, f.SCANNED_DATE
        FROM   {DB}.FILE_BATCH_FOLDER f
        WHERE  f.HEADER_ID = ? AND f.FOLDER_LEVEL = 'YEAR_MONTH' AND f.YEAR_MONTH = ?
          AND  f.ACTIVE_FLAG = 'Y'
        ORDER  BY f.FEED_NAME
    """, [header_id, year_month])


def get_files(folder_ids: List[int]) -> pd.DataFrame:
    if not folder_ids:
        return pd.DataFrame()
    return sql(f"""
        SELECT d.DETAIL_ID, f.FEED_NAME, d.ORIGINAL_FILE_NAME, d.CURRENT_FILE_NAME, d.FILE_TYPE,
               d.FILE_EXTENSION, d.FILE_SIZE_KB, d.VALID_DATE_FLAG, d.VALIDATION_MESSAGE,
               d.FILE_STATUS, d.AUTO_REJECT_FLAG, d.APPROVAL_STATUS, d.INGESTION_STATUS,
               d.RENAME_REQUIRED_FLAG, d.RENAME_STATUS, d.APPROVED_BY, d.APPROVED_DATE,
               d.RENAMED_BY, d.RENAMED_DATE, d.QUARANTINE_PATH, d.FOLDER_ID,
               COALESCE(d.STAGE_PATH, '') AS STAGE_PATH
        FROM   {DB}.FILE_BATCH_DETAIL d
        JOIN   {DB}.FILE_BATCH_FOLDER f ON d.FOLDER_ID = f.FOLDER_ID
        WHERE  d.FOLDER_ID IN ({in_list(len(folder_ids))})
        ORDER  BY f.FEED_NAME, d.APPROVAL_STATUS, d.ORIGINAL_FILE_NAME
    """, folder_ids)


def get_approval_counts(folder_ids: List[int]) -> Dict[str, int]:
    """Counts by APPROVAL_STATUS over every file of the folders (not trimmed by the gate)."""
    if not folder_ids:
        return {}
    df = sql(f"SELECT APPROVAL_STATUS AS STATUS, COUNT(*) AS CNT FROM {DB}.FILE_BATCH_DETAIL "
             f"WHERE FOLDER_ID IN ({in_list(len(folder_ids))}) GROUP BY APPROVAL_STATUS", folder_ids)
    return {str(r["STATUS"]): int(r["CNT"]) for _, r in df.iterrows()} if not df.empty else {}


def get_header_files(header_id: int) -> List[dict]:
    """Every file of the intake client, all months (for its file name patterns)."""
    df = sql(f"""
        SELECT d.DETAIL_ID, COALESCE(f.YEAR_MONTH, '') AS YEAR_MONTH,
               COALESCE(f.FEED_NAME, '') AS FEED_NAME,
               COALESCE(d.CURRENT_FILE_NAME, d.ORIGINAL_FILE_NAME, '') AS FILE_NAME,
               COALESCE(d.APPROVAL_STATUS, '') AS APPROVAL,
               COALESCE(d.FILE_STATUS, '') AS FILE_STATUS,
               COALESCE(d.INGESTION_STATUS, '') AS INGESTION
        FROM   {DB}.FILE_BATCH_DETAIL d
        JOIN   {DB}.FILE_BATCH_FOLDER f ON d.FOLDER_ID = f.FOLDER_ID
        WHERE  f.HEADER_ID = ? AND f.FOLDER_LEVEL = 'YEAR_MONTH' AND f.ACTIVE_FLAG = 'Y'
        ORDER  BY f.YEAR_MONTH, d.DETAIL_ID
    """, [header_id])
    return df.to_dict("records") if not df.empty else []


def get_enable_candidates(intake_client: str) -> List[Tuple[str, str, str]]:
    """The CFG_ENABLE registrations the stage upload would consider for this intake client:
    active, non-manual, CLIENT_NAME (or CLIENT_ID) is the client, or CLIENT_ID starts with it.
    [(client_id, file_type, step1_pick)]; utils.intake_rules.related_targets picks per enable."""
    cid = "TRIM(REGEXP_REPLACE(UPPER(TRIM(CLIENT_ID)), '[^A-Z0-9]+', '_'), '_')"
    cname = "TRIM(REGEXP_REPLACE(UPPER(TRIM(CLIENT_NAME)), '[^A-Z0-9]+', '_'), '_')"
    from utils.intake_rules import canonical
    client = canonical(intake_client)
    df = sql(f"""
        SELECT TRIM(CLIENT_ID) AS C, TRIM(FILE_TYPE) AS F,
               COALESCE(TRIM(CLIENT_STEP_FEED_PICK), '') AS P
        FROM   {DB}.CFG_ENABLE
        WHERE  COALESCE(IS_ACTIVE, TRUE) = TRUE
          AND  COALESCE(REGISTERED_VIA_MANUAL_ENTRY, FALSE) = FALSE
          AND  COALESCE(TRIM(CLIENT_ID), '') <> '' AND COALESCE(TRIM(FILE_TYPE), '') <> ''
          AND  ({cid} = ? OR STARTSWITH({cid}, ?) OR {cname} = ?)
        ORDER  BY 1
    """, [client, client + "_", client])
    return [(str(r["C"]), str(r["F"]), str(r["P"] or "")) for _, r in df.iterrows()] \
        if not df.empty else []


def get_routes(intake_client: str) -> List[StoredRoute]:
    """Every pattern route of the intake client (all its enables)."""
    prefix = f"intake_route:{intake_client.strip().upper()}:"
    df = sql(f"SELECT CONFIG_KEY, CONFIG_VALUE, COALESCE(UPDATED_BY, '') AS B, UPDATED_AT "
             f"FROM {DB}.CFG_SYSTEM_CONFIG WHERE STARTSWITH(CONFIG_KEY, ?) ORDER BY CONFIG_KEY",
             [prefix])
    out = []
    for _, r in df.iterrows():
        key = str(r["CONFIG_KEY"])
        parts = key[len(prefix):].split(":")
        at = r["UPDATED_AT"]
        at = None if at is None or pd.isna(at) else pd.Timestamp(at).to_pydatetime()
        route = route_parse(r["CONFIG_VALUE"], str(r["B"] or ""), at)
        if len(parts) == 2 and route is not None:
            out.append(StoredRoute(key, parts[0], route))
    return out


def stage_copies(detail_id: int) -> List[str]:
    """The extra copies the stage upload made of a file for a Copy route (STAGE_COPY rows)."""
    df = sql(f"SELECT ACTIVITY_MESSAGE AS M FROM {DB}.FILE_ACTIVITY_LOG WHERE DETAIL_ID = ? "
             "AND ACTIVITY_TYPE = 'STAGE_COPY' AND ACTIVITY_STATUS = 'SUCCESS'", [detail_id])
    seen = []
    for m in (df["M"] if not df.empty else []):
        p = copy_path(m)
        if p and p not in seen:
            seen.append(p)
    return seen


# -- write building blocks ---------------------------------------------------------------------

def _refresh(folder_ids, folder_status: str, header_id: int, user: str, is_approval: bool):
    """The folder's counters and status (and the approval stamp on an approval), then the
    header totals."""
    for fid in folder_ids:
        stamp = "APPROVED_BY = ?, APPROVED_DATE = CURRENT_TIMESTAMP(), " if is_approval else ""
        params = [folder_status, fid, fid] + ([user] if is_approval else []) + [user, fid]
        yield (f"UPDATE {DB}.FILE_BATCH_FOLDER SET FOLDER_STATUS = ?, "
               f"APPROVED_FILES = (SELECT COUNT(*) FROM {DB}.FILE_BATCH_DETAIL WHERE FOLDER_ID = ? "
               "AND APPROVAL_STATUS = 'APPROVED'), "
               f"REJECTED_FILES = (SELECT COUNT(*) FROM {DB}.FILE_BATCH_DETAIL WHERE FOLDER_ID = ? "
               "AND APPROVAL_STATUS = 'REJECTED'), "
               + stamp + "UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE FOLDER_ID = ?",
               params)
        yield (f"UPDATE {DB}.FILE_BATCH_HEADER SET "
               f"TOTAL_FOLDER_COUNT = (SELECT COUNT(*) FROM {DB}.FILE_BATCH_FOLDER WHERE HEADER_ID = ? "
               "AND ACTIVE_FLAG = 'Y'), "
               f"TOTAL_FILE_COUNT = (SELECT COUNT(*) FROM {DB}.FILE_BATCH_DETAIL D INNER JOIN "
               f"{DB}.FILE_BATCH_FOLDER F ON D.FOLDER_ID = F.FOLDER_ID WHERE F.HEADER_ID = ?), "
               "UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE HEADER_ID = ?",
               [header_id, header_id, user, header_id])


def _log(header_id, folder_id, detail_id, activity_type: str, message: str, user: str):
    """One FILE_ACTIVITY_LOG row: PROCESS_NAME 'STREAMLIT', status 'SUCCESS'."""
    return (f"INSERT INTO {DB}.FILE_ACTIVITY_LOG (HEADER_ID, FOLDER_ID, DETAIL_ID, PROCESS_NAME, "
            "ACTIVITY_TYPE, ACTIVITY_STATUS, ACTIVITY_MESSAGE, EXECUTED_BY) "
            "SELECT ?, ?, ?, ?, ?, 'SUCCESS', ?, ?",
            [header_id, folder_id, detail_id, PROCESS, activity_type, message, user])


# -- writes (one transaction each) -------------------------------------------------------------

def approve(detail_ids: List[int], folder_ids: List[int], header_id: int, user: str,
            full_bulk: bool, routes: Optional[Dict[int, str]] = None) -> None:
    """A full bulk (every pending file, client fully loaded) approves folder-wide and logs per
    folder; otherwise the picked files, logged per file. AUTO_REJECTED files are never approved.
    `routes`: a ROUTE activity row per routed file saying where the stage upload puts it."""
    s = []
    if full_bulk:
        s.append((f"UPDATE {DB}.FILE_BATCH_DETAIL SET APPROVAL_STATUS = 'APPROVED', "
                  "FILE_STATUS = 'APPROVED', APPROVED_BY = ?, APPROVED_DATE = CURRENT_TIMESTAMP(), "
                  "UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() "
                  f"WHERE FOLDER_ID IN ({in_list(len(folder_ids))}) "
                  "AND APPROVAL_STATUS NOT IN ('APPROVED', 'REJECTED') "
                  "AND FILE_STATUS != 'AUTO_REJECTED'", [user, user, *folder_ids]))
        s.extend(_refresh(folder_ids, "APPROVED", header_id, user, True))
        s.extend(_log(header_id, f, None, "APPROVAL", "Folder Approved", user) for f in folder_ids)
    else:
        s.append((f"UPDATE {DB}.FILE_BATCH_DETAIL SET APPROVAL_STATUS = 'APPROVED', "
                  "FILE_STATUS = 'APPROVED', APPROVED_BY = ?, APPROVED_DATE = CURRENT_TIMESTAMP(), "
                  "UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() "
                  f"WHERE DETAIL_ID IN ({in_list(len(detail_ids))}) "
                  "AND FILE_STATUS != 'AUTO_REJECTED'", [user, user, *detail_ids]))
        s.extend(_refresh(folder_ids, "IN_REVIEW", header_id, user, True))
        s.extend(_log(header_id, None, d, "APPROVAL", "File Approved", user) for d in detail_ids)
    for did, msg in (routes or {}).items():
        s.append(_log(header_id, None, did, "ROUTE", msg, user))
    run_in_transaction(s)


def reject(detail_ids: List[int], folder_ids: List[int], header_id: int, user: str,
           reason: str, full_bulk: bool) -> None:
    """Reject, with the same full-bulk / partial split. A blank reason gets the default."""
    reason = (reason or "").strip()
    setter = ("SET APPROVAL_STATUS = 'REJECTED', FILE_STATUS = 'REJECTED', "
              "INGESTION_STATUS = 'NOT_REQUIRED', REJECTED_BY = ?, REJECTED_DATE = CURRENT_TIMESTAMP(), "
              "REJECTION_REASON = ?, UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() ")
    s = []
    if full_bulk:
        why = reason or "Bulk rejected by SME"
        s.append((f"UPDATE {DB}.FILE_BATCH_DETAIL " + setter +
                  f"WHERE FOLDER_ID IN ({in_list(len(folder_ids))}) "
                  "AND APPROVAL_STATUS NOT IN ('APPROVED', 'REJECTED') "
                  "AND FILE_STATUS != 'AUTO_REJECTED'", [user, why, user, *folder_ids]))
        s.extend(_refresh(folder_ids, "REJECTED", header_id, user, False))
        s.extend(_log(header_id, f, None, "REJECTION", "Folder Rejected", user) for f in folder_ids)
    else:
        why = reason or "Rejected by SME"
        s.append((f"UPDATE {DB}.FILE_BATCH_DETAIL " + setter +
                  f"WHERE DETAIL_ID IN ({in_list(len(detail_ids))}) "
                  "AND FILE_STATUS != 'AUTO_REJECTED'", [user, why, user, *detail_ids]))
        s.extend(_refresh(folder_ids, "IN_REVIEW", header_id, user, False))
        s.extend(_log(header_id, None, d, "REJECTION",
                      f"File Rejected. Reason: {reason or 'N/A'}", user) for d in detail_ids)
    run_in_transaction(s)


def rename_and_approve(files: List[Tuple[int, int, str]], folder_ids: List[int], header_id: int,
                       user: str) -> None:
    """The corrected name and RENAME_STATUS = 'READY' in ONE statement per file (the .NET rename
    service picks them up together), all files in one transaction."""
    s = []
    for detail_id, folder_id, new_name in files:
        s.append((f"UPDATE {DB}.FILE_BATCH_DETAIL SET CURRENT_FILE_NAME = ?, "
                  "APPROVAL_STATUS = 'APPROVED', RENAME_STATUS = 'READY', RENAMED_BY = ?, "
                  "RENAMED_DATE = CURRENT_TIMESTAMP(), APPROVED_BY = ?, "
                  "APPROVED_DATE = CURRENT_TIMESTAMP(), UPDATED_BY = ?, "
                  "UPDATED_DATE = CURRENT_TIMESTAMP() WHERE DETAIL_ID = ?",
                  [new_name, user, user, user, detail_id]))
        s.append(_log(header_id, folder_id, detail_id, "RENAME_REQUEST",
                      f"Rename Approved. New name: {new_name}", user))
    s.extend(_refresh(folder_ids, "IN_REVIEW", header_id, user, True))
    run_in_transaction(s)


def reject_rename(files: List[Tuple[int, int]], folder_ids: List[int], header_id: int,
                  user: str, reason: str) -> None:
    """Reject from the rename queue (deliberately not the plain reject: these rows are
    AUTO_REJECTED, which the plain reject never touches)."""
    reason = (reason or "").strip()
    why = reason or "Rejected by SME from rename queue"
    ids = [d for d, _ in files]
    s = [(f"UPDATE {DB}.FILE_BATCH_DETAIL SET APPROVAL_STATUS = 'REJECTED', FILE_STATUS = 'REJECTED', "
          "RENAME_STATUS = 'NOT_REQUIRED', INGESTION_STATUS = 'NOT_REQUIRED', REJECTED_BY = ?, "
          "REJECTED_DATE = CURRENT_TIMESTAMP(), REJECTION_REASON = ?, UPDATED_BY = ?, "
          f"UPDATED_DATE = CURRENT_TIMESTAMP() WHERE DETAIL_ID IN ({in_list(len(ids))})",
          [user, why, user, *ids])]
    s.extend(_refresh(folder_ids, "IN_REVIEW", header_id, user, False))
    s.extend(_log(header_id, f, d, "REJECTION",
                  f"Rename request rejected. Reason: {reason or 'N/A'}", user) for d, f in files)
    run_in_transaction(s)


def revoke(detail_id: int, folder_id: int, file_status: str, target: str, folder_ids: List[int],
           header_id: int, user: str) -> None:
    """Back to PENDING with FILE_STATUS REUPLOAD (or NEW from INPIPELINE). Who approved or
    rejected it is kept."""
    if target not in ("REUPLOAD", "NEW"):
        raise ValueError("The revoke target must be REUPLOAD or NEW.")
    s = [(f"UPDATE {DB}.FILE_BATCH_DETAIL SET FILE_STATUS = ?, APPROVAL_STATUS = 'PENDING', "
          "INGESTION_STATUS = 'NOT_STARTED', UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() "
          "WHERE DETAIL_ID = ?", [target, user, detail_id])]
    s.extend(_refresh(folder_ids, "IN_REVIEW", header_id, user, False))
    s.append(_log(header_id, folder_id, detail_id, "REVOKE",
                  f"Revoked from {file_status} — reset to PENDING / {target}.", user))
    run_in_transaction(s)


# -- pattern routes (CFG_SYSTEM_CONFIG through the pipeline's procedures) ------------------------

def _proc_result(raw) -> Tuple[bool, str]:
    text = "" if raw is None else str(raw)
    try:
        o = json.loads(text)
    except ValueError:
        return False, text
    status = str(o.get("status", "")).upper() if isinstance(o, dict) else ""
    if status in ("OK", "SUCCESS"):
        return True, ""
    reason = o.get("reason") or o.get("message") or o.get("error") if isinstance(o, dict) else ""
    return False, str(reason or text)


def save_route(intake_client: str, enable: str, route: PatternRoute, user: str) -> Tuple[bool, str]:
    """Saves one pattern's route (SP_SYSTEM_CONFIG_UPSERT, MERGE on the key)."""
    key = route_config_key(intake_client, enable, route.pattern)
    value = route_serialize(route)
    if len(key) > ROUTE_MAX_KEY or len(value) > ROUTE_MAX_VALUE:
        return False, (f"The route is too long to keep ({len(value)} characters; at most "
                       f"{ROUTE_MAX_VALUE}). Shorten the client list.")
    label = f"Intake route {intake_client} / {enable}"[:256]
    description = (f"Files named like '{route.pattern}' are staged under {route.text}. "
                   "Set in the SFTP Ingestion File Review app.")[:1024]
    r = rows(f"CALL {DB}.SP_SYSTEM_CONFIG_UPSERT(?, ?, ?, ?, ?, ?, ?)",
             [key, value, "json", label, description, ROUTE_GROUP, user])
    return _proc_result(r[0][0] if r else None)


def remove_route(config_key: str) -> Tuple[bool, str]:
    """Removes one route (SP_SYSTEM_CONFIG_DELETE): the pattern's files go where they went
    before it."""
    r = rows(f"CALL {DB}.SP_SYSTEM_CONFIG_DELETE(?)", [config_key])
    return _proc_result(r[0][0] if r else None)
