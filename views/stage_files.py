"""
views/stage_files.py
Stage files, as the Meduit MDM desktop app's File Intake > Stage files: the four intake stages
(LANDING, ARCHIVE, FAILED, QUARANTINE) opened like folders, with Remove on a file or folder,
Download of a LANDING_STAGE file, and Upload files into LANDING_STAGE under the file normalizer's
naming.

Differences from the desktop app, because of what Streamlit can do:
- No timer: the desktop page re-lists every 20 seconds, which here would keep the warehouse busy
  for as long as a tab is open. The listing is read when the page opens, on Refresh and after
  every action, and files changed in the last 15 minutes are marked New.
- Sorting is the grid's own: click a column heading.
- Uploads go through the browser's file picker, which takes files up to the size Streamlit in
  Snowflake allows (200MB a file).
"""

from datetime import date, datetime, timedelta, timezone

import pandas as pd
import streamlit as st

from services import stage_service as stg
from utils.stage_rules import (KNOWN_SYSTEMS, UPLOAD_STAGE, ago, depth, format_size,
                               is_year_month, level, normalize_folder, parse_upload_path,
                               upload_plan, upload_problem)
from views.common import ask, bump, confirm_box, flash, gen, show_flash

NEW_FOR = timedelta(minutes=15)
MAX_DOWNLOAD = 200 << 20


def reload() -> None:
    for k in ("sf_list", "sf_stages", "sf_catalog", "sf_dl"):
        st.session_state.pop(k, None)


def _stages():
    if "sf_stages" not in st.session_state:
        st.session_state["sf_stages"] = stg.stages()
    return st.session_state["sf_stages"]


def _listing(stage: str):
    cache = st.session_state.setdefault("sf_list", {})
    if stage not in cache:
        cache[stage] = (datetime.now(), stg.list_stage(stage, ""))
    return cache[stage][1]


def _go(stage, folder: str = "") -> None:
    st.session_state["sf_stage"] = stage
    st.session_state["sf_folder"] = folder if stage else ""
    st.session_state.pop("sf_dl", None)
    bump("sf_gen")


def _is_new(when, now) -> bool:
    return when is not None and now - when <= NEW_FOR


def render() -> None:
    show_flash()
    stage = st.session_state.get("sf_stage")
    folder = st.session_state.get("sf_folder", "")
    try:
        if stage is None:
            _top()
        else:
            _inside(stage, folder)
    except Exception as e:  # noqa: BLE001 - a listing error is shown, never a crash
        st.error(f"The stage could not be listed: {e}")


def _top() -> None:
    st.markdown('<div class="note">The intake stages. Open one to see its folders and files; Remove '
                'deletes from the Snowflake stage.</div>', unsafe_allow_html=True)
    stages = [s for s in _stages() if s[2]]
    if not stages:
        st.info("None of the intake stages exist in this database.")
        return
    now = datetime.now(timezone.utc)
    rows = []
    for name, comment, _ in stages:
        entries = _listing(name)
        newest = max((e.modified for e in entries if e.modified), default=None)
        rows.append({"Stage": name, "Files": len(entries),
                     "Size": format_size(sum(e.size for e in entries)),
                     "Last modified": ago(newest, now),
                     "New": "New" if any(_is_new(e.modified, now) for e in entries) else "",
                     "Comment": comment})
    event = st.dataframe(pd.DataFrame(rows), hide_index=True, use_container_width=True,
                         on_select="rerun", selection_mode="single-row",
                         key=f"sf_top_{gen('sf_gen')}")
    if event.selection.rows:
        _go(rows[event.selection.rows[0]]["Stage"])
        st.rerun()
    st.caption("Select a stage to open it.")


def _crumbs(stage: str, folder: str) -> None:
    parts = [p for p in folder.split("/") if p]
    labels = ["Stages", stage] + parts
    cols = st.columns([1] * len(labels) + [max(1, 10 - len(labels))])
    for i, label in enumerate(labels):
        last = i == len(labels) - 1
        if cols[i].button(label, key=f"sf_crumb_{i}_{gen('sf_gen')}", disabled=last,
                          use_container_width=True):
            if i == 0:
                _go(None)
            else:
                _go(stage, "/".join(parts[:i - 1]) + "/" if i > 1 else "")
            st.rerun()


def _inside(stage: str, folder: str) -> None:
    entries = _listing(stage)
    here = [e for e in entries if e.path.startswith(folder)]
    # Stages have no empty folders: a folder that lost its last file is gone, so step up.
    while folder and not here:
        parent = folder.rstrip("/")
        folder = parent[:parent.rfind("/") + 1] if "/" in parent else ""
        st.session_state["sf_folder"] = folder
        here = [e for e in entries if e.path.startswith(folder)]
    _crumbs(stage, folder)
    comment = next((c for s, c, _ in _stages() if s == stage), "")
    listed = st.session_state.get("sf_list", {}).get(stage, (None,))[0]
    st.markdown(f'<div class="note">{len(here):,} {"file" if len(here) == 1 else "files"} &middot; '
                f'{format_size(sum(e.size for e in here))}'
                + (f" &middot; {comment}" if comment and not folder else "")
                + (f" &middot; listed {listed:%H:%M:%S}" if listed else "") + "</div>",
                unsafe_allow_html=True)

    now = datetime.now(timezone.utc)
    rows = level(entries, folder)
    if not rows:
        st.info(f"{stage} is empty." if not folder else "This folder is empty.")
    else:
        df = pd.DataFrame([{
            "": "\U0001F4C1" if r.is_folder else "\U0001F4C4", "Name": r.name,
            "Files": r.files if r.is_folder else None, "Size": format_size(r.size),
            "Last modified": ago(r.modified, now),
            "Modified (UTC)": r.modified.strftime("%Y-%m-%d %H:%M:%S") if r.modified else "",
            "New": "New" if (any(_is_new(e.modified, now) for e in entries if e.path.startswith(r.path))
                             if r.is_folder else _is_new(r.modified, now)) else ""} for r in rows])
        event = st.dataframe(df, hide_index=True, use_container_width=True, on_select="rerun",
                             selection_mode="single-row", key=f"sf_rows_{gen('sf_gen')}",
                             column_config={"": st.column_config.TextColumn(width="small"),
                                            "Name": st.column_config.TextColumn(width="large")})
        row = rows[event.selection.rows[0]] if event.selection.rows else None
        _row_actions(stage, folder, row)

    if stage == UPLOAD_STAGE:
        with st.expander("Upload files", expanded=bool(st.session_state.get("sf_upload_open"))):
            _upload(folder)


def _row_actions(stage: str, folder: str, row) -> None:
    c1, c2, c3, _ = st.columns([2, 2, 2, 6])
    if c1.button("Open", type="primary", disabled=row is None or not row.is_folder,
                 use_container_width=True):
        _go(stage, row.path)
        st.rerun()
    can_dl = row is not None and not row.is_folder and stage == UPLOAD_STAGE
    if c2.button("Download", disabled=not can_dl, use_container_width=True,
                 help="A LANDING_STAGE file, saved by your browser."):
        if row.size > MAX_DOWNLOAD:
            st.error(f"{row.name} is {format_size(row.size)}; files over {format_size(MAX_DOWNLOAD)} "
                     "are downloaded in Snowsight.")
        else:
            with st.spinner(f"Reading {row.name}..."):
                data = stg.download(stage, row.path)
            if data is None:
                st.warning(f"{row.name} is no longer in {stage}: it has probably been loaded and "
                           "moved. Refresh to see the folder now.")
            else:
                st.session_state["sf_dl"] = (row.path, row.name, data)
    dl = st.session_state.get("sf_dl")
    if dl and row is not None and dl[0] == row.path:
        st.download_button(f"Save {dl[1]}", dl[2], file_name=dl[1], key=f"sf_save_{gen('sf_gen')}")
    if c3.button("Remove", disabled=row is None, use_container_width=True):
        where = f"@DEX.{stage}/{row.path}"
        landing = (" A file still in LANDING_STAGE has not been loaded yet: it will not load."
                   if stage == "LANDING_STAGE" else "")
        if row.is_folder:
            ask("sf_remove", f"Remove the folder {row.name}?",
                f"All {row.files:,} file(s) ({format_size(row.size)}) under {where} are deleted from "
                f"the Snowflake stage. This cannot be undone.{landing}", "Remove folder",
                danger=True, stage=stage, path=row.path, folder=True, name=row.name, files=row.files)
        else:
            ask("sf_remove", f"Remove {row.name}?",
                f"The file is deleted from @DEX.{stage}/{folder}. This cannot be undone.{landing}",
                "Remove", danger=True, stage=stage, path=row.path, folder=False, name=row.name, files=1)

    c = st.session_state.get("_confirm")
    require = ""
    if c and c["action"] == "sf_remove" and c["payload"]["folder"]:
        require = f"Yes, delete {c['payload']['files']:,} file(s) from {c['payload']['stage']}"
    choice, p = confirm_box("sf_remove", require=require)
    if choice == "ok":
        try:
            if p["folder"]:
                n = stg.remove_folder(p["stage"], p["path"])
                flash(f"Removed the folder {p['name']} ({n:,} file(s)) from {p['stage']}.")
            else:
                gone = stg.remove_file(p["stage"], p["path"])
                flash(f"Removed {p['name']} from {p['stage']}." if gone
                      else f"{p['name']} was already gone from {p['stage']}.", "success" if gone else "info")
        except Exception as e:  # noqa: BLE001
            flash(f"Nothing more was removed: {e}", "error")
        st.session_state.get("sf_list", {}).pop(p["stage"], None)
        bump("sf_gen")
        st.rerun()


# -- Upload files ------------------------------------------------------------------------------

def _catalog() -> pd.DataFrame:
    if "sf_catalog" not in st.session_state:
        try:
            st.session_state["sf_catalog"] = stg.enable_folders()
        except Exception:  # noqa: BLE001 - typing the path still works
            st.session_state["sf_catalog"] = pd.DataFrame(columns=["SL", "CID", "FT", "EN", "ACT"])
    return st.session_state["sf_catalog"]


def _index(options, value, default=0) -> int:
    return options.index(value) if value in options else default


def _upload(folder: str) -> None:
    st.session_state["sf_upload_open"] = True
    g = gen("sf_up")
    st.markdown(f'<div class="note">Files go to <b>{stg.DB}.{UPLOAD_STAGE}</b> under service line / '
                'client / enable / year_month and are saved under the file normalizer\'s name '
                '({ENABLE}_{file name}_{business date yyyyMMdd}); the pipeline picks them up within '
                'about a minute. A file whose name carries no date is not uploaded.</div>',
                unsafe_allow_html=True)
    cat = _catalog()
    here = [p.upper() for p in folder.split("/") if p]
    systems = list(KNOWN_SYSTEMS) + sorted({s for s in cat["SL"] if s not in KNOWN_SYSTEMS}) \
        if not cat.empty else list(KNOWN_SYSTEMS)

    c1, c2, c3, c4 = st.columns([1, 3, 2, 2])
    system = c1.selectbox("Service line", systems, index=_index(systems, here[0] if here else None),
                          key=f"sf_up_sys_{g}")
    clients = sorted(set(cat[cat["SL"] == system]["CID"])) if not cat.empty else []
    client = c2.selectbox("Client", clients, key=f"sf_up_client_{g}_{system}",
                          index=_index(clients, here[1] if len(here) > 1 else None),
                          ) if clients else None
    enables = cat[(cat["SL"] == system) & (cat["CID"] == client)].sort_values(
        ["ACT", "FT"], ascending=[False, True]) if client and not cat.empty else pd.DataFrame()
    fts = list(enables["FT"]) if not enables.empty else []
    labels = {r.FT: r.FT + (f"  ({r.EN})" if r.EN and r.EN.upper() != r.FT.upper() else "")
              + ("" if r.ACT else "  - inactive") for r in enables.itertuples()} if fts else {}
    enable = c3.selectbox("Enable", fts, key=f"sf_up_enable_{g}_{system}_{client}",
                          index=_index(fts, here[2] if len(here) > 2 else None),
                          format_func=lambda x: labels.get(x, x)) if fts else None
    months = ["", *_months_for(system, client, enable)]
    month = c4.selectbox("Year-month", months, key=f"sf_up_month_{g}_{system}_{client}_{enable}",
                         index=_index(months, here[3] if len(here) > 3 and is_year_month(here[3]) else ""),
                         format_func=lambda m: m or "Each file's business date")
    typed = st.text_input("Or type the path", key=f"sf_up_typed_{g}",
                          placeholder="MCD2 / MCD2_VALLEY_HOPE_ASSOCIATION / VALHNBP / 2026_10")
    picked_path = "/".join(p for p in (system, client, enable, month) if p) if enable else ""
    raw = typed.strip() or picked_path
    path, error = parse_upload_path(raw) if raw else (None, "")
    if not raw:
        st.caption("Pick the client and enable (or type the path) to upload.")
    elif path is None:
        folder_ok, _ = normalize_folder(raw)
        if folder_ok is not None and depth(folder_ok) < 3:
            st.caption("Continue the path down to the enable: service line / client / enable / "
                       "year_month. The year_month may be left out: each file then goes to the "
                       "month of its business date.")
        else:
            st.error(error)
    else:
        month_text = path.year_month or "<year_month of each file's business date>"
        st.caption(f"Saved in {UPLOAD_STAGE}/{path.enable_folder}{month_text}/ as "
                   f"{path.enable}_<file name>_<business date yyyyMMdd>.")
        try:
            known_client, known_enable = stg.registered(path.client, path.enable)
            if not known_client:
                st.warning(f"{path.client} is not a registered client (CFG_CLIENT): the pipeline "
                           "would quarantine its files as UNKNOWN_CLIENT_FOLDER. Check the client folder.")
            elif not known_enable:
                st.warning(f"{path.enable} is not one of {path.client}'s feeds in CFG_ENABLE "
                           "(FILE_TYPE) yet. Check the enable folder, or onboard the feed first.")
        except Exception:  # noqa: BLE001 - only a warning
            pass

    files = st.file_uploader("Files", accept_multiple_files=True, key=f"sf_up_files_{g}") or []
    today = date.today()
    planned, refused = [], []
    for f in files:
        problem = upload_problem(f.size)
        plan = upload_plan(path, f.name, today) if path else None
        if problem:
            refused.append(f"{f.name} - {problem}")
        elif path and plan is None:
            refused.append(f"{f.name} - there is no date in its name (the file normalizer takes the "
                           "business date from the file name: 20261023, 10232026, 102326, "
                           "2026-10-23, Oct2026 ...). Rename the file so its name carries its date.")
        elif plan is not None:
            planned.append((f, plan))
    if refused:
        st.error("Not uploaded:\n\n" + "\n".join(f"- {r}" for r in refused))
    if planned:
        st.dataframe(pd.DataFrame([{"File": f.name, "Size": format_size(f.size),
                                    "Business date": p.business_date.isoformat(),
                                    "Saved as": p.path} for f, p in planned]),
                     hide_index=True, use_container_width=True)
    if st.button("Upload", type="primary", disabled=not planned or path is None, key=f"sf_up_go_{g}"):
        clash = {}
        for f, p in planned:
            clash.setdefault(p.path.upper(), []).append(f.name)
        clash = {k: v for k, v in clash.items() if len(v) > 1}
        if clash:
            st.error("Two files would get the same name:\n\n"
                     + "\n".join(f"- {k}: {', '.join(v)}" for k, v in clash.items())
                     + "\n\nLeave one of them out and upload again.")
        else:
            replaced = []
            for fold in dict.fromkeys(p.folder for _, p in planned):
                names = stg.file_names(fold)
                replaced += [p.path for _, p in planned if p.folder == fold and p.file_name in names]
            if replaced:
                ask("sf_upload", f"Replace {len(replaced)} file(s)?",
                    f"{UPLOAD_STAGE} already has:\n\n" + "\n".join(f"- {n}" for n in replaced[:8])
                    + (f"\n- and {len(replaced) - 8} more" if len(replaced) > 8 else "")
                    + "\n\nThe pipeline registers each path once, so a replaced file that was loaded "
                      "before is not loaded again.", "Replace", warn=True)
            else:
                _do_upload(planned, path, today)
    choice, _p = confirm_box("sf_upload")
    if choice == "ok":
        _do_upload(planned, path, today)


def _months_for(system, client, enable):
    """Existing month folders of the enable, then this month and the 12 before it."""
    existing = []
    if system and client and enable:
        try:
            existing = stg.month_folders(f"{system}/{client}/{enable}/")
        except Exception:  # noqa: BLE001
            existing = []
    months = list(existing)
    d = date.today().replace(day=1)
    for _ in range(13):
        m = d.strftime("%Y_%m")
        if m not in months:
            months.append(m)
        d = (d - timedelta(days=1)).replace(day=1)
    return sorted(months, reverse=True)


def _do_upload(planned, path, today) -> None:
    done, failed = [], []
    bar = st.progress(0.0)
    for i, (f, plan) in enumerate(planned):
        try:
            done.append(stg.upload(plan, f.name, f.getvalue(), today))
        except Exception as e:  # noqa: BLE001 - each file says why
            failed.append(f"{f.name}: {e}")
        bar.progress((i + 1) / len(planned))
    st.session_state.get("sf_list", {}).pop(UPLOAD_STAGE, None)
    folders = list(dict.fromkeys(p.folder for _, p in planned if p.path in done))
    if done:
        _go(UPLOAD_STAGE, folders[0] if len(folders) == 1 else path.enable_folder)
        bump("sf_up")
    if failed:
        flash(f"{len(done)} of {len(planned)} file(s) uploaded. Not uploaded:\n\n"
              + "\n".join(f"- {x}" for x in failed), "warning")
    else:
        flash(f"Uploaded {len(done)} file(s) to {UPLOAD_STAGE}/"
              + (done[0] if len(done) == 1 else path.enable_folder))
    st.rerun()
