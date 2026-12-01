"""
views/common.py
What the three pages share: the stylesheet, the in-page confirmation step and small helpers.

Streamlit has no modal dialog on the runtime Streamlit in Snowflake uses (1.35), so every action
that changes something is asked for in two steps: the action button stores what was asked
(ask()), the page shows a confirmation box with the details and Confirm / Cancel (confirm_box()),
and only Confirm runs it - with the rows that were picked when it was asked.
"""

import pandas as pd
import streamlit as st


CSS = """
<style>
    [data-testid="stSidebar"] { background-color: #1B2A4A !important; }
    [data-testid="stSidebar"] label,
    [data-testid="stSidebar"] p,
    [data-testid="stSidebar"] span,
    [data-testid="stSidebar"] .stMarkdown { color: #FFFFFF !important; }
    [data-testid="stSidebar"] hr { border-color: #2E4270 !important; }
    [data-testid="stSidebar"] button p,
    [data-testid="stSidebar"] button span,
    [data-testid="stSidebar"] button div { color: inherit !important; }

    .app-brand  { font-size:1.05rem; font-weight:700; color:#FFFFFF; letter-spacing:0.5px; margin-bottom:4px; }
    .app-sub    { font-size:0.75rem; color:#94A3B8; margin-bottom:1.5rem; }
    .page-title { font-size:1.4rem; font-weight:700; color:#1B2A4A;
                  border-bottom:2px solid #0097A7; padding-bottom:6px; margin-bottom:4px; }
    .page-desc  { font-size:0.82rem; color:#64748B; margin-bottom:0.6rem; }
    .crumbs     { font-size:0.85rem; color:#64748B; margin:4px 0 8px 0; }

    .chip      { display:inline-block; padding:3px 12px; border-radius:999px;
                 font-size:0.78rem; font-weight:600; margin-right:8px; margin-bottom:8px; }
    .chip-pend { background:#EFF6FF; color:#1D4ED8; border:1px solid #BFDBFE; }
    .chip-appr { background:#ECFDF5; color:#065F46; border:1px solid #6EE7B7; }
    .chip-rej  { background:#FEF2F2; color:#991B1B; border:1px solid #FECACA; }
    .chip-ren  { background:#FEFCE8; color:#854D0E; border:1px solid #FDE047; }

    .tbl-header { font-size:0.75rem; font-weight:700; color:#0097A7; text-transform:uppercase;
                  letter-spacing:0.5px; padding:8px 0 6px 0; border-bottom:1px solid #E2E8F0;
                  margin-bottom:4px; }
    .note       { font-size:0.8rem; color:#64748B; margin:2px 0 8px 0; }

    /* Primary buttons (approve, confirm, upload) green; the rest keep the theme's look. Both the
       older `kind=` and the newer `data-testid` selectors are listed: the attribute changed
       between the local Streamlit and the one Streamlit in Snowflake runs. */
    section.main button[kind="primary"],
    [data-testid="stMain"] button[kind="primary"],
    section.main button[data-testid="stBaseButton-primary"],
    [data-testid="stMain"] button[data-testid="stBaseButton-primary"] {
        background-color:#16A34A !important; border-color:#16A34A !important; color:#FFFFFF !important;
    }
    section.main button[kind="primary"]:hover,
    [data-testid="stMain"] button[kind="primary"]:hover,
    section.main button[data-testid="stBaseButton-primary"]:hover,
    [data-testid="stMain"] button[data-testid="stBaseButton-primary"]:hover {
        background-color:#15803D !important; border-color:#15803D !important;
    }
    section.main button p, [data-testid="stMain"] button p { white-space:nowrap !important; }

    /* The page and sub-page switchers are radios drawn as tabs. */
    div[role="radiogroup"] { gap: 0.4rem 1.4rem; flex-wrap: wrap; }
</style>
"""


def apply_css() -> None:
    st.markdown(CSS, unsafe_allow_html=True)


def bump(name: str) -> None:
    """A new key generation for a page's grids, so a rerun after an action starts them clean."""
    st.session_state[name] = st.session_state.get(name, 0) + 1


def gen(name: str) -> int:
    return st.session_state.get(name, 0)


# -- the confirmation step ---------------------------------------------------------------------

_KEY = "_confirm"


def ask(action: str, title: str, body: str, ok: str, danger: bool = False, warn: bool = False,
        alt: str = "", **payload) -> None:
    """Store an action to be confirmed; the page shows it with confirm_box(action)."""
    st.session_state[_KEY] = {"action": action, "title": title, "body": body, "ok": ok,
                              "alt": alt, "danger": danger, "warn": warn, "payload": payload}


def asked(action: str):
    c = st.session_state.get(_KEY)
    return c if c and c["action"] == action else None


def cancel() -> None:
    st.session_state.pop(_KEY, None)


def confirm_box(action: str, require: str = ""):
    """Shows the confirmation for `action` when one is waiting. Returns (choice, payload): choice
    'ok', 'alt' (a second confirm button, e.g. Copy beside Move) or None. `require` adds a tick
    box that must be ticked first (removing a whole folder)."""
    c = asked(action)
    if not c:
        return None, None
    box = st.error if c["danger"] else st.warning if c["warn"] else st.info
    box(f"**{c['title']}**\n\n{c['body']}")
    ticked = st.checkbox(require, key=f"_confirm_tick_{action}") if require else True
    cols = st.columns([2, 2, 2, 6]) if c["alt"] else st.columns([2, 2, 8])
    choice = None
    if cols[0].button(c["ok"], type="primary", key=f"_confirm_ok_{action}",
                      disabled=not ticked, use_container_width=True):
        choice = "ok"
    if c["alt"] and cols[1].button(c["alt"], type="primary", key=f"_confirm_alt_{action}",
                                   disabled=not ticked, use_container_width=True):
        choice = "alt"
    cancel_col = cols[2] if c["alt"] else cols[1]
    if cancel_col.button("Cancel", key=f"_confirm_cancel_{action}", use_container_width=True):
        cancel()
        st.rerun()
    if choice:
        cancel()
    return choice, c["payload"]


# -- small helpers -----------------------------------------------------------------------------

def flash(text: str, kind: str = "success") -> None:
    """A message shown once, on the next run (after st.rerun())."""
    st.session_state["_flash"] = (kind, text)


def show_flash() -> None:
    f = st.session_state.pop("_flash", None)
    if f:
        getattr(st, f[0], st.info)(f[1])


def cell(value) -> str:
    """Blank for nulls; timestamps to the minute."""
    if value is None:
        return ""
    try:
        if pd.isna(value):
            return ""
    except (TypeError, ValueError):
        pass
    if isinstance(value, pd.Timestamp):
        return value.strftime("%Y-%m-%d %H:%M")
    return str(value)


def text(value) -> str:
    return cell(value).strip()
