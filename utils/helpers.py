"""
utils/helpers.py
Shared helper functions.

Database / schema come from utils.config — never hardcoded. See .env.example.
"""

import streamlit as st

from utils import config
from utils.session import get_session

session = get_session()
DB = config.fq()


def _streamlit_user():
    """The identity of the person actually viewing the app, if Streamlit knows it.

    Streamlit renamed this API: `st.experimental_user` in older versions (which is
    what Streamlit in Snowflake 1.35 has), `st.user` from 1.42 on (and the old name
    is gone by 1.58). Try both rather than pinning to either.
    """
    for attr in ("user", "experimental_user"):
        holder = getattr(st, attr, None)
        if holder is None:
            continue
        for key in ("user_name", "email", "name"):
            try:
                value = getattr(holder, key, None)
                if value is None and hasattr(holder, "get"):
                    value = holder.get(key)
            except Exception:
                continue
            if isinstance(value, str) and value.strip():
                return value.strip()
    return None


def me() -> str:
    """Who is using the app — for the sidebar caption and every audit column.

    Prefers the Streamlit viewer identity over CURRENT_USER(). A Streamlit in
    Snowflake app runs with OWNER'S RIGHTS, so CURRENT_USER() returns whoever owns
    the app, not the SME clicking Approve. Using it would stamp the same owner name
    into APPROVED_BY / REJECTED_BY / RENAMED_BY for every action, by every person.

    Falls back to CURRENT_USER() when Streamlit has no identity to offer — which is
    the normal case for a local `streamlit run` with no authentication configured.
    """
    return _streamlit_user() or session.sql("SELECT CURRENT_USER()").collect()[0][0]


def log_activity(folder_id, detail_id, header_id,
                 activity_type, process_name, status, message, user):
    h  = "NULL" if header_id is None else str(header_id)
    fo = "NULL" if folder_id is None else str(folder_id)
    d  = "NULL" if detail_id is None else str(detail_id)
    session.sql(f"""
        INSERT INTO {DB}.FILE_ACTIVITY_LOG
            (HEADER_ID, FOLDER_ID, DETAIL_ID,
             PROCESS_NAME, ACTIVITY_TYPE, ACTIVITY_STATUS,
             ACTIVITY_MESSAGE, EXECUTED_BY)
        VALUES ({h}, {fo}, {d},
                '{process_name}', '{activity_type}', '{status}',
                $${message}$$, '{user}')
    """).collect()


def log_bulk(folder_id: int, header_id: int, detail_ids: list,
             activity_type: str, process_name: str, message: str, user: str):
    for did in detail_ids:
        log_activity(folder_id, did, header_id,
                     activity_type, process_name, "SUCCESS", message, user)
