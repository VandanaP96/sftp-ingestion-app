"""
SFTP Ingestion - File Intake (Streamlit in Snowflake)

The web version of the Meduit MDM desktop app's File Intake module: approve, reject, rename or
revoke incoming files before they load, and look after the files in the intake stages.

    File review         Pending review / Rename required / Already actioned / File patterns
    Stage files         the four intake stages: browse, remove, download, upload
    Normalized clients  the file normalizer's client / enable match workbook

Database / schema are resolved by utils.config - from SNOWFLAKE_DATABASE / SNOWFLAKE_SCHEMA (env
or .env) when set, otherwise from the running session's own context. Nothing here is hardcoded.

Run locally with:  python -m streamlit run streamlit_app.py     (NOT `python streamlit_app.py`)
"""

import streamlit as st

from utils.helpers import me
from views import file_review, normalized_clients, stage_files
from views.common import apply_css, cancel

st.set_page_config(page_title="SFTP File Intake", page_icon="\U0001F4C2", layout="wide")
apply_css()

PAGES = {
    "File review": (file_review.render, file_review.reload),
    "Stage files": (stage_files.render, stage_files.reload),
    "Normalized clients": (normalized_clients.render, normalized_clients.reload),
}

user = me()

with st.sidebar:
    st.markdown('<div class="app-brand">\U0001F4C2 Meduit MDM</div>', unsafe_allow_html=True)
    st.markdown('<div class="app-sub">SFTP Ingestion - File Intake</div>', unsafe_allow_html=True)
    st.markdown("---")
    file_review.sidebar_select()
    st.markdown("---")
    if st.button("\U0001F504 Refresh", use_container_width=True):
        for _render, reload in PAGES.values():
            reload()
        cancel()
        st.rerun()
    st.markdown(f"<div style='font-size:0.72rem;color:#94A3B8;margin-top:8px;'>Logged in as {user}</div>",
                unsafe_allow_html=True)

st.markdown('<div class="page-title">File Intake</div>', unsafe_allow_html=True)
st.markdown('<div class="page-desc">Approve, reject, rename or revoke incoming files before they '
            'load, and look after the files in the intake stages.</div>', unsafe_allow_html=True)

# The three tabs of the desktop app's File Intake, across the top of the page.
page = st.radio("Page", list(PAGES), horizontal=True, key="page", label_visibility="collapsed",
                on_change=cancel)
render, _reload = PAGES[page]
render()
