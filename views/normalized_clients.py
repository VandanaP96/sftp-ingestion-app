"""
views/normalized_clients.py
Normalized clients, as the Meduit MDM desktop app's File Intake > Normalized clients: the file
normalizer's client / enable match workbook, every sheet, read-only, with a search across the
sheet and value filters per column. The workbook is published to @DEX.APP_RELEASE_STAGE/reports/
(build\\publish-report.ps1 of the desktop app) and read into memory from there, nowhere else.
It is downloaded again only when a newer one was published.

The desktop app has Excel-style filter menus in the column headings; Streamlit's grid has none,
so a column and its values are picked above the grid instead. Sorting is the grid's own: click a
column heading.
"""

import pandas as pd
import streamlit as st

from services import stage_service as stg
from utils.xlsx import read_xlsx
from views.common import show_flash


def reload() -> None:
    st.session_state.pop("nc_stamp", None)


def _workbook():
    """[(sheet, DataFrame)] of the published workbook, or None when none is published."""
    stamp = st.session_state.get("nc_stamp")
    if stamp is None:
        stamp = stg.workbook_stamp() or ""
        st.session_state["nc_stamp"] = stamp
    if not stamp:
        return None, ""
    cache = st.session_state.get("nc_book")
    if cache and cache[0] == stamp:
        return cache[1], stamp
    data = stg.workbook_bytes()
    sheets = []
    for name, grid in read_xlsx(data) if data else []:
        if not grid:
            sheets.append((name, pd.DataFrame()))
            continue
        header, seen = [], {}
        for i, h in enumerate(grid[0]):
            h = h.strip() or f"Column {i + 1}"
            seen[h] = seen.get(h, 0) + 1
            header.append(h if seen[h] == 1 else f"{h} ({seen[h]})")
        body = [r + [""] * (len(header) - len(r)) for r in grid[1:]]
        sheets.append((name, pd.DataFrame(body, columns=header)))
    st.session_state["nc_book"] = (stamp, sheets)
    return sheets, stamp


def render() -> None:
    show_flash()
    try:
        sheets, stamp = _workbook()
    except Exception as e:  # noqa: BLE001
        st.error(f"The workbook could not be read: {e}")
        return
    if sheets is None:
        st.info("The client / enable match workbook has not been published to this database yet. "
                "It is published with the desktop app's build\\publish-report.ps1.")
        return
    if not sheets:
        st.error("The published workbook could not be read. Publish it again with "
                 "build\\publish-report.ps1.")
        return
    st.markdown(f'<div class="note">Workbook published {stamp}</div>', unsafe_allow_html=True)
    names = [n for n, _ in sheets]
    sheet = st.radio("Sheet", names, horizontal=True, key="nc_sheet", label_visibility="collapsed")
    df = dict(sheets)[sheet]
    if df.empty:
        st.info("This sheet is empty.")
        return

    filters = st.session_state.setdefault("nc_filters", {}).setdefault(sheet, {})
    c1, c2, c3 = st.columns([4, 3, 5])
    search = c1.text_input("Search the sheet", key=f"nc_search_{sheet}")
    col = c2.selectbox("Filter a column", ["", *df.columns], key=f"nc_col_{sheet}",
                       format_func=lambda c: c or "(pick a column)")
    if col:
        counts = df[col].fillna("").value_counts()
        values = sorted(counts.index, key=lambda v: str(v).upper())
        chosen = c3.multiselect(f"Keep the rows whose {col} is", values,
                                default=[v for v in filters.get(col, []) if v in values],
                                key=f"nc_vals_{sheet}_{col}",
                                format_func=lambda v: f"{v if str(v).strip() else '(Blanks)'}  ({counts[v]:,})")
        if chosen:
            filters[col] = chosen
        else:
            filters.pop(col, None)

    view = df
    for c, vals in filters.items():
        if c in view.columns:
            view = view[view[c].fillna("").isin(vals)]
    if search.strip():
        s = search.strip().lower()
        mask = view.apply(lambda r: r.astype(str).str.lower().str.contains(s, regex=False).any(), axis=1)
        view = view[mask]

    active = ", ".join(f"{c} ({len(v)})" for c, v in filters.items())
    st.markdown(f'<div class="note">Showing {len(view):,} of {len(df):,} rows'
                + (f" &middot; filtered on {active}" if active else "") + "</div>",
                unsafe_allow_html=True)
    if (filters or search.strip()) and st.button("Clear filters", key=f"nc_clear_{sheet}"):
        st.session_state["nc_filters"][sheet] = {}
        for k in [k for k in st.session_state if str(k).startswith(f"nc_vals_{sheet}_")
                  or k in (f"nc_search_{sheet}", f"nc_col_{sheet}")]:
            del st.session_state[k]
        st.rerun()
    st.dataframe(view, hide_index=True, use_container_width=True, height=560)
