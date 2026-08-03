"""
services/snowflake_services.py
All Snowflake read/write operations — schema v2 (3-status model)
Database : MEDUIT_MDM | Schema : DEX
Enable hierarchy: FILE_BATCH_FOLDER has FOLDER_LEVEL = ENABLE / YEAR_MONTH
"""

import pandas as pd
from snowflake.snowpark.context import get_active_session

session = get_active_session()
DB = "MEDUIT_MDM.DEX"


def sql(query: str) -> pd.DataFrame:
    return session.sql(query).to_pandas()

def execute(query: str):
    session.sql(query).collect()


# ── read ──────────────────────────────────────────────────────────────────────

def get_clients() -> pd.DataFrame:
    """Only return clients that are onboarded in CFG_CLIENT."""
    return sql(f"""
        SELECT h.HEADER_ID, h.CLIENT_CODE, h.CLIENT_NAME
        FROM   {DB}.FILE_BATCH_HEADER h
        INNER JOIN {DB}.CFG_CLIENT c
               ON h.CLIENT_CODE = c.DISPLAY_NAME
        WHERE  h.ACTIVE_FLAG = 'Y'
        ORDER  BY h.CLIENT_NAME
    """)


def is_fully_loaded(client_code: str) -> bool:
    """Returns True if the client has at least one COMPLETE record in CTL_LANDING_LOAD."""
    result = sql(f"""
        SELECT COUNT(*) AS CNT
        FROM   {DB}.CTL_LANDING_LOAD l
        JOIN   {DB}.CFG_CLIENT c ON l.CLIENT_ID = c.CLIENT_ID
        WHERE  c.DISPLAY_NAME = '{client_code}'
          AND  l.STATUS       = 'COMPLETE'
    """)
    return int(result.iloc[0]["CNT"]) > 0


def get_year_months(header_id: int) -> pd.DataFrame:
    """Distinct YEAR_MONTH values across ALL enables for a client."""
    return sql(f"""
        SELECT DISTINCT YEAR_MONTH
        FROM   {DB}.FILE_BATCH_FOLDER
        WHERE  HEADER_ID    = {header_id}
          AND  FOLDER_LEVEL = 'YEAR_MONTH'
          AND  ACTIVE_FLAG  = 'Y'
          AND  YEAR_MONTH   IS NOT NULL
        ORDER  BY YEAR_MONTH DESC
    """)


def get_folder_ids(header_id: int, year_month: str) -> pd.DataFrame:
    """All FOLDER_IDs (one per enable) for a client + year-month combination."""
    return sql(f"""
        SELECT f.FOLDER_ID, f.FEED_NAME, f.FOLDER_PATH,
               f.FOLDER_STATUS, f.SCANNED_DATE
        FROM   {DB}.FILE_BATCH_FOLDER f
        WHERE  f.HEADER_ID    = {header_id}
          AND  f.FOLDER_LEVEL = 'YEAR_MONTH'
          AND  f.YEAR_MONTH   = '{year_month}'
          AND  f.ACTIVE_FLAG  = 'Y'
        ORDER  BY f.FEED_NAME
    """)


def get_files(folder_ids: list) -> pd.DataFrame:
    """Files across all enables for the selected client + year-month."""
    ids = ", ".join(str(i) for i in folder_ids)
    return sql(f"""
        SELECT d.DETAIL_ID,
               f.FEED_NAME,
               d.ORIGINAL_FILE_NAME,
               d.CURRENT_FILE_NAME,
               d.FILE_TYPE,
               d.FILE_EXTENSION,
               d.FILE_SIZE_KB,
               d.VALID_DATE_FLAG,
               d.VALIDATION_MESSAGE,
               d.FILE_STATUS,
               d.AUTO_REJECT_FLAG,
               d.APPROVAL_STATUS,
               d.RENAME_REQUIRED_FLAG,
               d.RENAME_STATUS,
               d.APPROVED_BY,
               d.APPROVED_DATE,
               d.RENAMED_BY,
               d.RENAMED_DATE,
               d.QUARANTINE_PATH,
               d.FOLDER_ID
        FROM   {DB}.FILE_BATCH_DETAIL d
        JOIN   {DB}.FILE_BATCH_FOLDER f ON d.FOLDER_ID = f.FOLDER_ID
        WHERE  d.FOLDER_ID IN ({ids})
        ORDER  BY f.FEED_NAME, d.APPROVAL_STATUS, d.ORIGINAL_FILE_NAME
    """)


def get_approval_counts(folder_ids: list) -> dict:
    """Approval status counts across all enables for selected year-month."""
    ids = ", ".join(str(i) for i in folder_ids)
    df = sql(f"""
        SELECT APPROVAL_STATUS AS STATUS, COUNT(*) AS CNT
        FROM   {DB}.FILE_BATCH_DETAIL
        WHERE  FOLDER_ID IN ({ids})
        GROUP  BY APPROVAL_STATUS
    """)
    counts = df.set_index("STATUS")["CNT"].to_dict() if not df.empty else {}
    auto = sql(f"""
        SELECT COUNT(*) AS CNT FROM {DB}.FILE_BATCH_DETAIL
        WHERE  FOLDER_ID IN ({ids}) AND FILE_STATUS = 'AUTO_REJECTED'
    """)
    counts["AUTO_REJECTED"] = int(auto.iloc[0]["CNT"]) if not auto.empty else 0
    return counts


# ── folder + header refresh ───────────────────────────────────────────────────

def _refresh_folder(folder_id: int, folder_status: str, header_id: int, user: str):
    execute(f"""
        UPDATE {DB}.FILE_BATCH_FOLDER
        SET    FOLDER_STATUS  = '{folder_status}',
               APPROVED_FILES = (SELECT COUNT(*) FROM {DB}.FILE_BATCH_DETAIL
                                  WHERE FOLDER_ID = {folder_id}
                                    AND APPROVAL_STATUS = 'APPROVED'),
               REJECTED_FILES = (SELECT COUNT(*) FROM {DB}.FILE_BATCH_DETAIL
                                  WHERE FOLDER_ID = {folder_id}
                                    AND APPROVAL_STATUS = 'REJECTED'),
               APPROVED_BY    = '{user}',
               APPROVED_DATE  = CURRENT_TIMESTAMP(),
               UPDATED_BY     = '{user}',
               UPDATED_DATE   = CURRENT_TIMESTAMP()
        WHERE  FOLDER_ID = {folder_id}
    """)
    execute(f"""
        UPDATE {DB}.FILE_BATCH_HEADER
        SET    TOTAL_FOLDER_COUNT = (
                   SELECT COUNT(*) FROM {DB}.FILE_BATCH_FOLDER
                   WHERE  HEADER_ID = {header_id} AND ACTIVE_FLAG = 'Y'),
               TOTAL_FILE_COUNT  = (
                   SELECT COUNT(*) FROM {DB}.FILE_BATCH_DETAIL D
                   INNER JOIN {DB}.FILE_BATCH_FOLDER F ON D.FOLDER_ID = F.FOLDER_ID
                   WHERE  F.HEADER_ID = {header_id}),
               UPDATED_BY        = '{user}',
               UPDATED_DATE      = CURRENT_TIMESTAMP()
        WHERE  HEADER_ID = {header_id}
    """)


# ── approve ───────────────────────────────────────────────────────────────────

def approve_all(folder_ids: list, header_id: int, user: str):
    """Full bulk approve — all files across all enables for selected year-month."""
    ids = ", ".join(str(i) for i in folder_ids)
    execute(f"""
        UPDATE {DB}.FILE_BATCH_DETAIL
        SET    APPROVAL_STATUS = 'APPROVED',
               FILE_STATUS     = 'APPROVED',
               APPROVED_BY     = '{user}',
               APPROVED_DATE   = CURRENT_TIMESTAMP(),
               UPDATED_BY      = '{user}',
               UPDATED_DATE    = CURRENT_TIMESTAMP()
        WHERE  FOLDER_ID IN ({ids})
          AND  APPROVAL_STATUS NOT IN ('APPROVED', 'REJECTED')
          AND  FILE_STATUS != 'AUTO_REJECTED'
    """)
    for fid in folder_ids:
        _refresh_folder(fid, 'APPROVED', header_id, user)


def approve_files(detail_ids: list, folder_ids: list, header_id: int, user: str):
    """Partial approve — selected files only via DETAIL_ID list."""
    ids = ", ".join(str(i) for i in detail_ids)
    execute(f"""
        UPDATE {DB}.FILE_BATCH_DETAIL
        SET    APPROVAL_STATUS = 'APPROVED',
               FILE_STATUS     = 'APPROVED',
               APPROVED_BY     = '{user}',
               APPROVED_DATE   = CURRENT_TIMESTAMP(),
               UPDATED_BY      = '{user}',
               UPDATED_DATE    = CURRENT_TIMESTAMP()
        WHERE  DETAIL_ID IN ({ids})
          AND  FILE_STATUS != 'AUTO_REJECTED'
    """)
    for fid in folder_ids:
        _refresh_folder(fid, 'IN_REVIEW', header_id, user)


# ── reject ────────────────────────────────────────────────────────────────────

def reject_all(folder_ids: list, header_id: int, user: str, reason: str):
    """Full bulk reject — all files across all enables for selected year-month."""
    ids    = ", ".join(str(i) for i in folder_ids)
    reason = (reason or "Bulk rejected by SME").replace("'", "''")
    execute(f"""
        UPDATE {DB}.FILE_BATCH_DETAIL
        SET    APPROVAL_STATUS   = 'REJECTED',
               FILE_STATUS       = 'REJECTED',
               INGESTION_STATUS  = 'NOT_REQUIRED',
               REJECTED_BY       = '{user}',
               REJECTED_DATE     = CURRENT_TIMESTAMP(),
               REJECTION_REASON  = '{reason}',
               UPDATED_BY        = '{user}',
               UPDATED_DATE      = CURRENT_TIMESTAMP()
        WHERE  FOLDER_ID IN ({ids})
          AND  APPROVAL_STATUS NOT IN ('APPROVED', 'REJECTED')
          AND  FILE_STATUS != 'AUTO_REJECTED'
    """)
    for fid in folder_ids:
        _refresh_folder(fid, 'REJECTED', header_id, user)


def reject_files(detail_ids: list, folder_ids: list, header_id: int,
                 user: str, reason: str):
    """Partial reject — selected files only via DETAIL_ID list."""
    ids    = ", ".join(str(i) for i in detail_ids)
    reason = (reason or "Rejected by SME").replace("'", "''")
    execute(f"""
        UPDATE {DB}.FILE_BATCH_DETAIL
        SET    APPROVAL_STATUS   = 'REJECTED',
               FILE_STATUS       = 'REJECTED',
               INGESTION_STATUS  = 'NOT_REQUIRED',
               REJECTED_BY       = '{user}',
               REJECTED_DATE     = CURRENT_TIMESTAMP(),
               REJECTION_REASON  = '{reason}',
               UPDATED_BY        = '{user}',
               UPDATED_DATE      = CURRENT_TIMESTAMP()
        WHERE  DETAIL_ID IN ({ids})
          AND  FILE_STATUS != 'AUTO_REJECTED'
    """)
    for fid in folder_ids:
        _refresh_folder(fid, 'IN_REVIEW', header_id, user)


# ── rename & approve ──────────────────────────────────────────────────────────

def rename_and_approve(detail_id: int, new_name: str, folder_ids: list,
                       header_id: int, user: str):
    safe_name = new_name.replace("'", "''")
    execute(f"""
        UPDATE {DB}.FILE_BATCH_DETAIL
        SET    CURRENT_FILE_NAME = '{safe_name}',
               APPROVAL_STATUS   = 'APPROVED',
               RENAME_STATUS     = 'READY',
               APPROVED_BY       = '{user}',
               APPROVED_DATE     = CURRENT_TIMESTAMP(),
               UPDATED_BY        = '{user}',
               UPDATED_DATE      = CURRENT_TIMESTAMP()
        WHERE  DETAIL_ID = {detail_id}
    """)
    for fid in folder_ids:
        _refresh_folder(fid, 'IN_REVIEW', header_id, user)


# ── activity log ──────────────────────────────────────────────────────────────

def log_action(header_id: int, folder_id, detail_id,
               activity_type: str, status: str, message: str, user: str):
    h = str(header_id)
    f = "NULL" if folder_id is None else str(folder_id)
    d = "NULL" if detail_id is None else str(detail_id)
    execute(f"""
        INSERT INTO {DB}.FILE_ACTIVITY_LOG
            (HEADER_ID, FOLDER_ID, DETAIL_ID,
             PROCESS_NAME, ACTIVITY_TYPE, ACTIVITY_STATUS,
             ACTIVITY_MESSAGE, EXECUTED_BY)
        VALUES ({h}, {f}, {d},
                'STREAMLIT', '{activity_type}', '{status}',
                $${message}$$, '{user}')
    """)


def get_activity_log(folder_ids: list) -> pd.DataFrame:
    ids = ", ".join(str(i) for i in folder_ids)
    return sql(f"""
        SELECT l.ACTIVITY_ID,
               f.FEED_NAME,
               d.ORIGINAL_FILE_NAME AS FILE_NAME,
               l.PROCESS_NAME,
               l.ACTIVITY_TYPE,
               l.ACTIVITY_STATUS,
               l.ACTIVITY_MESSAGE,
               l.EXECUTED_BY,
               l.EXECUTED_TIME
        FROM   {DB}.FILE_ACTIVITY_LOG l
        LEFT JOIN {DB}.FILE_BATCH_DETAIL d ON l.DETAIL_ID = d.DETAIL_ID
        LEFT JOIN {DB}.FILE_BATCH_FOLDER f ON l.FOLDER_ID = f.FOLDER_ID
        WHERE  l.FOLDER_ID IN ({ids})
           OR  l.DETAIL_ID IN (
                   SELECT DETAIL_ID FROM {DB}.FILE_BATCH_DETAIL
                   WHERE  FOLDER_ID IN ({ids})
               )
        ORDER  BY l.EXECUTED_TIME DESC
        LIMIT  100
    """)