"""
views/file_review.py
File review, as the Meduit MDM desktop app's File Intake > File review: for one client and
year-month, the pending files (approve or reject, all or some), the files that need a new name
(fix the name and approve, or reject), the files already actioned (revoke, which also removes the
file's copies from the stages the pipeline reads), and the client's file name patterns (send a
pattern to the client its files are for). Every action is confirmed first and written as one
transaction.

The data of one client + month is read once and kept for the session, so ticking rows does not
query Snowflake again; Refresh, a different client or month, and every action read it again.
"""

from typing import Dict, List

import pandas as pd
import streamlit as st

from services import snowflake_service as svc
from services import stage_service as stg
from utils.helpers import me
from utils.intake_rules import (REVOCABLE, build_patterns, pattern_matches, pattern_of,
                                related_targets, rename_problem, revoke_target, route_copy,
                                route_for, route_missed_by, route_move, stage_relative_path)
from utils.stage_rules import LIVE_STAGES
from views.common import (ask, bump, cell, confirm_box, flash, gen, show_flash, text)

VIEWS = ("pending", "rename", "done", "patterns")


# -- loading -----------------------------------------------------------------------------------

def _clients() -> pd.DataFrame:
    if "fr_clients" not in st.session_state:
        st.session_state["fr_clients"] = svc.get_clients()
    return st.session_state["fr_clients"]


def reload() -> None:
    """Refresh: the client list, the months and the files are read again."""
    for k in ("fr_clients", "fr_months", "fr_data", "fr_missing"):
        st.session_state.pop(k, None)
    bump("fr_gen")


def _months(header_id: int) -> List[str]:
    cache = st.session_state.get("fr_months")
    if cache and cache[0] == header_id:
        return cache[1]
    months = svc.get_year_months(header_id)
    st.session_state["fr_months"] = (header_id, months)
    return months


def _load(client: dict, ym: str) -> dict:
    key = (int(client["HEADER_ID"]), ym, gen("fr_gen"))
    cache = st.session_state.get("fr_data")
    if cache and cache[0] == key:
        return cache[1]
    data = _build(client, ym)
    st.session_state["fr_data"] = (key, data)
    return data


def _build(client: dict, ym: str) -> dict:
    header_id = int(client["HEADER_ID"])
    client_id = str(client["CLIENT_ID"])
    pipeline_ids = [p.strip() for p in str(client.get("PIPELINE_IDS") or "").split("|") if p.strip()]

    folders = svc.get_folders(header_id, ym)
    folder_ids = [int(x) for x in folders["FOLDER_ID"]] if not folders.empty else []
    feeds = [str(x) for x in folders["FEED_NAME"]] if not folders.empty else []
    files_df = svc.get_files(folder_ids)
    counts = svc.get_approval_counts(folder_ids)
    routes = svc.get_routes(client_id)
    every = svc.get_header_files(header_id)
    candidates = svc.get_enable_candidates(client_id)

    names = {}
    for e in [f["FEED_NAME"] for f in every] + feeds + [r.enable for r in routes]:
        if e and e.upper() not in names:
            names[e.upper()] = e
    related = {u: related_targets(candidates, e) for u, e in names.items()}
    enable_count = len({e.upper() for e in [f["FEED_NAME"] for f in every] + feeds if e})

    def routes_of(enable: str):
        return [r.route for r in routes if r.enable.upper() == (enable or "").upper()]

    routed_to = [t.client_id for r in routes for t in r.route.targets]
    completed = svc.completed_clients(pipeline_ids + routed_to)
    files = files_df.to_dict("records") if not files_df.empty else []
    for f in files:
        f["ROUTE"] = route_for(routes_of(f["FEED_NAME"]), f["CURRENT_FILE_NAME"])

    def gated(f) -> bool:
        r = f["ROUTE"]
        if r is not None:
            return not any(t.client_id.upper() in completed for t in r.targets)
        return not any(p.upper() in completed for p in pipeline_ids)

    # The onboarding gate: one file per enable (the first in load order) until the client has a
    # complete load; a routed file waits for the clients it is routed to, one per routed client.
    gated_files = [f for f in files if gated(f)]
    fully_loaded = not gated_files
    if not fully_loaded:
        first, seen = set(), set()
        for f in gated_files:
            k = (f["FOLDER_ID"], f["ROUTE"].text if f["ROUTE"] else "")
            if k not in seen:
                seen.add(k)
                first.add(f["DETAIL_ID"])
        files = [f for f in files if not gated(f) or f["DETAIL_ID"] in first]

    missed = []
    for f in files:
        if f["APPROVAL_STATUS"] == "APPROVED":
            staged = route_missed_by(f["ROUTE"], f["STAGE_PATH"])
            if staged is not None:
                missed.append((f, staged))
    route_miss = ""
    if missed:
        staged_under = ", ".join(dict.fromkeys(s for _, s in missed))
        routed = ", ".join(dict.fromkeys(t.client_id for f, _ in missed for t in f["ROUTE"].targets))
        names3 = "; ".join(f["CURRENT_FILE_NAME"] for f, _ in missed[:3])
        route_miss = (f"{len(missed)} approved file(s) were staged under {staged_under} although "
                      f"their pattern is routed to {routed} ({names3}{' ...' if len(missed) > 3 else ''}). "
                      "The stage upload service on the server has not applied the route: it is an "
                      "older ShareNormalizer build. Once the server runs the build with file name "
                      "pattern routes, Revoke these files (Already actioned) and approve them again.")

    pending, renames, done = [], [], []
    for f in files:
        a = f["APPROVAL_STATUS"]
        if a == "PENDING":
            n = len(related.get(str(f["FEED_NAME"]).upper(), []))
            f["UNPLACED"] = f["ROUTE"] is None and n > 1
            f["GOES_TO"] = f["ROUTE"].text if f["ROUTE"] else (f"Not routed ({n} clients)" if n > 1 else "")
            pending.append(f)
        elif a == "RENAME_REQUIRED":
            renames.append(f)
        elif a in ("APPROVED", "REJECTED") and f["FILE_STATUS"] != "AUTO_REJECTED":
            done.append(f)

    patterns = build_patterns(every, routes, related)
    shared = [(names.get(u, u), t) for u, t in related.items() if len(t) > 1]
    note = ""
    if shared:
        open_n = sum(1 for p in patterns if p.unplaced)
        note = (" ".join(f"{e} is registered under {len(t)} clients "
                         f"({', '.join(x.client_id for x in t)})." for e, t in shared)
                + " The stage upload cannot tell which one a file is for, so it stages it under the "
                  "client's own folder and the pipeline quarantines it."
                + (f" Send each pattern to its client before approving: {open_n} pattern(s) are not "
                   "routed yet." if open_n else " Every pattern is routed."))

    return {"folder_ids": folder_ids, "feeds": feeds, "counts": counts, "fully_loaded": fully_loaded,
            "pending": pending, "renames": renames, "done": done, "patterns": patterns,
            "related": related, "enable_count": enable_count, "every": every,
            "route_miss": route_miss, "pattern_note": note, "client_id": client_id,
            "client_name": str(client["CLIENT_NAME"]), "header_id": int(client["HEADER_ID"])}


# -- the page ----------------------------------------------------------------------------------

def sidebar_select() -> None:
    """Client and year-month, drawn in the left panel (call inside `with st.sidebar`). The pick,
    or why there is none, is kept in st.session_state['_fr_pick'] for render()."""
    st.session_state["_fr_pick"] = None
    if "fr_missing" not in st.session_state:
        st.session_state["fr_missing"] = svc.missing_tables()
    missing = st.session_state["fr_missing"]
    if missing:
        st.session_state["_fr_pick"] = (f"File Intake is not set up in this database: "
                                        f"{', '.join(missing)} not found. The intake tables live "
                                        "where the SFTP ingestion service writes them.")
        return
    clients = _clients()
    if clients.empty:
        st.session_state["_fr_pick"] = "No active clients."
        return
    by_id = {int(r["HEADER_ID"]): r.to_dict() for _, r in clients.iterrows()}
    ids = list(by_id)
    if st.session_state.get("fr_client") not in by_id:
        st.session_state["fr_client"] = ids[0]
    st.markdown("**Client**")
    header_id = st.selectbox("Client", ids, key="fr_client", label_visibility="collapsed",
                             format_func=lambda i: by_id[i]["CLIENT_NAME"])
    months = _months(header_id)
    st.markdown("**Year-Month**")
    if not months:
        st.caption("No folders for this client.")
        st.session_state["_fr_pick"] = "No folders for this client."
        return
    ym_key = f"fr_ym_{header_id}"
    if st.session_state.get(ym_key) not in months:
        st.session_state[ym_key] = months[0]
    ym = st.selectbox("Year-month", months, key=ym_key, label_visibility="collapsed")
    st.session_state["_fr_pick"] = (by_id[header_id], ym)


def render() -> None:
    show_flash()
    picked = st.session_state.get("_fr_pick")
    if not isinstance(picked, tuple):
        if picked:
            (st.error if picked.startswith("File Intake is not set up") else st.info)(picked)
        return
    client, ym = picked

    d = _load(client, ym)
    counts = d["counts"]
    st.markdown(
        "<div>"
        f'<span class="chip chip-pend">{counts.get("PENDING", 0)} Pending</span>'
        f'<span class="chip chip-appr">{counts.get("APPROVED", 0)} Approved</span>'
        f'<span class="chip chip-rej">{counts.get("REJECTED", 0)} Rejected</span>'
        f'<span class="chip chip-ren">{counts.get("RENAME_REQUIRED", 0)} Rename required</span>'
        "</div>", unsafe_allow_html=True)
    if not d["folder_ids"]:
        st.warning("No enable folders found for this client and year-month.")
        return
    st.markdown(f'<div class="page-desc">{d["client_name"]} &nbsp;&middot;&nbsp; {ym} '
                f'&nbsp;&middot;&nbsp; Enables: {", ".join(d["feeds"])}</div>', unsafe_allow_html=True)
    if not d["fully_loaded"]:
        st.warning(f"**{d['client_name']}** is onboarded but not fully loaded. Showing 1 file per "
                   "enable (and per routed client) until loading is complete.")
    if d["route_miss"]:
        st.warning(d["route_miss"])

    labels = {"pending": f"Pending review ({len(d['pending'])})",
              "rename": f"Rename required ({len(d['renames'])})",
              "done": f"Already actioned ({len(d['done'])})",
              "patterns": f"File patterns ({len(d['patterns'])})"}
    view = st.radio("View", VIEWS, horizontal=True, key="fr_view", label_visibility="collapsed",
                    format_func=lambda v: labels[v])
    {"pending": _pending, "rename": _rename, "done": _done, "patterns": _patterns}[view](d)


def _done_and_reload(message: str) -> None:
    flash(message)
    st.session_state.pop("fr_data", None)
    bump("fr_gen")
    st.rerun()


def _failed(e: Exception) -> None:
    st.error(f"Nothing was changed - the action was rolled back as a whole: {e}")


# -- Pending review ----------------------------------------------------------------------------

def _pending(d: dict) -> None:
    rows = d["pending"]
    if not rows:
        st.caption("No files pending review.")
        return
    df = pd.DataFrame([{
        "ID": int(f["DETAIL_ID"]), "Enable": text(f["FEED_NAME"]), "File name": text(f["CURRENT_FILE_NAME"]),
        "Type": text(f["FILE_TYPE"]), "Size (KB)": text(f["FILE_SIZE_KB"]),
        "Valid date": text(f["VALID_DATE_FLAG"]), "Validation": text(f["VALIDATION_MESSAGE"]),
        "MDM load": text(f["INGESTION_STATUS"]), "Goes to": f["GOES_TO"]} for f in rows])
    failed = [text(f["INGESTION_STATUS"]) == "FAILED" for f in rows]
    if any(failed):
        st.caption(f"{sum(failed)} file(s) shown in red previously failed to load into MDM "
                   "(INGESTION_STATUS = FAILED).")
    styled = df.style.apply(lambda r: ["background-color: #FEE2E2" if failed[r.name] else ""
                                       for _ in r], axis=1)
    event = st.dataframe(styled, hide_index=True, use_container_width=True, on_select="rerun",
                         selection_mode="multi-row", key=f"fr_pending_{gen('fr_gen')}",
                         column_config={"ID": st.column_config.NumberColumn(width="small"),
                                        "File name": st.column_config.TextColumn(width="large")})
    picked = [rows[i] for i in event.selection.rows]
    n, total = len(picked), len(rows)
    st.markdown('<div class="note">' + (
        "Tick the files to act on (the header box ticks them all)." if n == 0
        else f"All {total} pending file(s) selected." if n == total
        else f"{n} of {total} files selected - partial action.") + "</div>", unsafe_allow_html=True)

    reason = st.text_input("Rejection reason (optional)", key=f"fr_reason_{gen('fr_gen')}",
                           placeholder="e.g. Wrong period, duplicate batch...")
    b1, b2, _ = st.columns([2, 2, 8])
    bulk = n > 0 and n == total and d["fully_loaded"]
    if b1.button("Approve", type="primary", disabled=n == 0, use_container_width=True):
        _ask_approve(d, picked, bulk)
    if b2.button("Reject", disabled=n == 0, use_container_width=True):
        r = reason.strip()
        ask("reject", f"Reject {n} file(s)?",
            "Rejected files are moved to the reject archive and never load."
            + (" No reason given - the default reason is recorded." if not r else f" Reason: {r}"),
            "Reject", warn=True, ids=[int(f["DETAIL_ID"]) for f in picked], bulk=bulk, reason=r)

    choice, p = confirm_box("approve")
    if choice == "ok":
        try:
            svc.approve(p["ids"], d["folder_ids"], d["header_id"], me(), p["bulk"], p["routed"])
            _done_and_reload(f"Approved {len(p['ids'])} file(s).")
        except Exception as e:  # noqa: BLE001 - shown to the person, nothing written
            _failed(e)
    choice, p = confirm_box("reject")
    if choice == "ok":
        try:
            svc.reject(p["ids"], d["folder_ids"], d["header_id"], me(), p["reason"], p["bulk"])
            _done_and_reload(f"Rejected {len(p['ids'])} file(s).")
        except Exception as e:  # noqa: BLE001
            _failed(e)


def _ask_approve(d: dict, picked: List[dict], bulk: bool) -> None:
    related = d["related"]
    unplaced = [f for f in picked if f.get("UNPLACED")]
    routed = {int(f["DETAIL_ID"]): f"Routed by file name pattern '{f['ROUTE'].pattern}' to {f['ROUTE'].text}."
              for f in picked if f["ROUTE"] is not None}
    warn = ""
    if unplaced:
        warn += (f"\n\n{len(unplaced)} of them have no pattern route while {unplaced[0]['FEED_NAME']} "
                 "is registered under several clients: the stage upload cannot tell which client "
                 "they are for, so they will be quarantined. Send their pattern to its client in "
                 "File patterns first.")

    # A file named like another enable's files (a copy of GCPRECAL's withdrawal file sitting in the
    # GCPNB folder): only where the pattern is more at home under another enable than this one.
    look = []
    for f in picked:
        if f["ROUTE"] is not None:
            continue
        same: Dict[str, int] = {}
        shown: Dict[str, str] = {}
        for x in d["every"]:
            if pattern_matches(f["ORIGINAL_FILE_NAME"], x["FILE_NAME"]) or \
                    pattern_matches(f["CURRENT_FILE_NAME"], x["FILE_NAME"]):
                u = str(x["FEED_NAME"]).upper()
                same[u] = same.get(u, 0) + 1
                shown.setdefault(u, x["FEED_NAME"])
        own = same.get(str(f["FEED_NAME"]).upper(), 0)
        others = [shown[u] for u, c in same.items() if u != str(f["FEED_NAME"]).upper() and c > own]
        if others:
            look.append((f, others))
    if look:
        f0 = look[0][0]
        feeds = ", ".join(f"'{e}'" for e in dict.fromkeys(e for _, o in look for e in o))
        warn += (f"\n\n{len(look)} of them are named like the files of {feeds} "
                 f"(\"{pattern_of(f0['ORIGINAL_FILE_NAME'])}\"), not like {f0['FEED_NAME']}'s own: "
                 "they look like another feed's files put in this folder, and approving loads them "
                 f"as {f0['FEED_NAME']}. Reject them here if that feed already has them, or send "
                 "their pattern to its client in File patterns.")

    # An enable no onboarded feed of the client is named after: with more than one enable the stage
    # upload cannot fall back to the client's only feed, so the pipeline quarantines the files.
    orphan = list(dict.fromkeys(
        f["FEED_NAME"] for f in picked
        if f["ROUTE"] is None and d["enable_count"] > 1
        and not related.get(str(f["FEED_NAME"]).upper())))
    if orphan:
        warn += (f"\n\nNo onboarded feed of this client is the enable {', '.join(repr(o) for o in orphan)}, "
                 "so the stage upload cannot tell which feed its files are for: they are staged "
                 "under a fallback folder and the pipeline quarantines them. In Onboarding, open the "
                 "client, pick the enable as the Feed on step 1 and save the feed again (or register "
                 "a feed for it), then approve.")

    route_aware = True
    if routed:
        try:
            route_aware = svc.stage_upload_applies_routes()
        except Exception:  # noqa: BLE001 - only a warning
            route_aware = True
    if not route_aware:
        warn += (f"\n\nThe stage upload service has not placed any file by a route yet, so the "
                 f"server may still run the ShareNormalizer build without routes (that build stages "
                 f"these {len(routed)} file(s) under the intake client's own folder, where they are "
                 "quarantined). Update the server's ShareNormalizer first; after its first routed "
                 "upload this warning goes away.")

    body = (("Every pending file of these enables is approved. " if bulk else "")
            + "Approved files are picked up by the SFTP ingestion service, staged into Snowflake "
              "and archived."
            + (f" {len(routed)} follow a file name pattern route and are staged under its client."
               if routed else "") + warn)
    ask("approve", f"Approve {len(picked)} file(s)?", body,
        "Approve anyway" if warn else "Approve", warn=bool(warn),
        ids=[int(f["DETAIL_ID"]) for f in picked], bulk=bulk, routed=routed)


# -- Rename required ---------------------------------------------------------------------------

def _rename(d: dict) -> None:
    rows = d["renames"]
    if not rows:
        st.caption("No files need a new name.")
        return
    st.caption("Type the corrected file name in the grid, then rename and approve. Files you do "
               "not want at all can be rejected instead.")
    g = gen("fr_gen")
    select_all = st.checkbox("Select all files", value=True, key=f"fr_ren_all_{g}")
    df = pd.DataFrame([{
        "Select": select_all, "ID": int(f["DETAIL_ID"]), "Enable": text(f["FEED_NAME"]),
        "Original file name": text(f["ORIGINAL_FILE_NAME"]),
        "Corrected file name": text(f["CURRENT_FILE_NAME"]),
        "Reason": text(f["VALIDATION_MESSAGE"])} for f in rows])
    edited = st.data_editor(
        df, hide_index=True, use_container_width=True, num_rows="fixed",
        key=f"fr_ren_{g}_{int(select_all)}",
        disabled=["ID", "Enable", "Original file name", "Reason"],
        column_config={"Select": st.column_config.CheckboxColumn(width="small"),
                       "ID": st.column_config.NumberColumn(width="small"),
                       "Corrected file name": st.column_config.TextColumn(width="large")})
    picked = [(rows[i], str(edited.loc[i, "Corrected file name"] or "").strip())
              for i in range(len(rows)) if bool(edited.loc[i, "Select"])]
    st.caption(f"{len(picked)} of {len(rows)} file(s) selected.")
    reason = st.text_input("Rejection reason (optional - used by Reject)", key=f"fr_ren_reason_{g}",
                           placeholder="e.g. Not a data file, superseded batch...")
    b1, b2, _ = st.columns([3, 2, 7])
    if b1.button("Rename and approve", type="primary", disabled=not picked, use_container_width=True):
        problems = [p for p in (rename_problem(f["ORIGINAL_FILE_NAME"], name) for f, name in picked) if p]
        if problems:
            st.error("Cannot submit - fix the following and try again:\n\n"
                     + "\n".join(f"- {p}" for p in problems))
        else:
            ask("rename", f"Rename and approve {len(picked)} file(s)?",
                "The SFTP ingestion service moves each file under its corrected name, then loads it.",
                "Rename and approve",
                files=[(int(f["DETAIL_ID"]), int(f["FOLDER_ID"]), name) for f, name in picked])
    if b2.button("Reject", disabled=not picked, use_container_width=True):
        ask("rename_reject", f"Reject {len(picked)} file(s) from the rename queue?",
            "They are archived as rejected and never load.", "Reject", warn=True,
            files=[(int(f["DETAIL_ID"]), int(f["FOLDER_ID"])) for f, _ in picked], reason=reason.strip())

    choice, p = confirm_box("rename")
    if choice == "ok":
        try:
            svc.rename_and_approve([tuple(x) for x in p["files"]], d["folder_ids"], d["header_id"], me())
            _done_and_reload(f"{len(p['files'])} file(s) renamed and approved.")
        except Exception as e:  # noqa: BLE001
            _failed(e)
    choice, p = confirm_box("rename_reject")
    if choice == "ok":
        try:
            svc.reject_rename([tuple(x) for x in p["files"]], d["folder_ids"], d["header_id"], me(),
                              p["reason"])
            _done_and_reload(f"Rejected {len(p['files'])} file(s).")
        except Exception as e:  # noqa: BLE001
            _failed(e)


# -- Already actioned --------------------------------------------------------------------------

def _done(d: dict) -> None:
    rows = d["done"]
    if not rows:
        st.caption("No files have been approved or rejected for this client and year-month.")
        return
    df = pd.DataFrame([{
        "ID": int(f["DETAIL_ID"]), "Enable": text(f["FEED_NAME"]), "File name": text(f["CURRENT_FILE_NAME"]),
        "Type": text(f["FILE_TYPE"]), "Approval": text(f["APPROVAL_STATUS"]),
        "Approved by": text(f["APPROVED_BY"]), "Approved date": cell(f["APPROVED_DATE"]),
        "File status": text(f["FILE_STATUS"]),
        "Can revoke": "Yes" if f["FILE_STATUS"] in REVOCABLE else ""} for f in rows])
    event = st.dataframe(df, hide_index=True, use_container_width=True, on_select="rerun",
                         selection_mode="single-row", key=f"fr_done_{gen('fr_gen')}",
                         column_config={"ID": st.column_config.NumberColumn(width="small"),
                                        "File name": st.column_config.TextColumn(width="large")})
    st.markdown('<div class="note">Select a file to revoke it: it goes back to Pending and the SFTP '
                'ingestion service restores it. Only archived, reject-archived and in-pipeline files '
                'can be revoked.</div>', unsafe_allow_html=True)
    f = rows[event.selection.rows[0]] if event.selection.rows else None
    can = f is not None and f["FILE_STATUS"] in REVOCABLE
    if st.button("Revoke", type="primary", disabled=not can):
        _ask_revoke(f)

    choice, p = confirm_box("revoke")
    if choice == "ok":
        try:
            svc.revoke(p["id"], p["folder"], p["status"], p["target"], d["folder_ids"],
                       d["header_id"], me())
        except Exception as e:  # noqa: BLE001
            _failed(e)
            return
        failed = []
        for stage, path in p["copies"]:
            try:
                stg.remove_file(stage, path)
            except Exception as e:  # noqa: BLE001 - reported, the revoke itself stands
                failed.append(f"{stage}: {path}: {e}")
        if failed:
            flash("The file was revoked, but a stage copy is still there:\n\n" + "\n".join(failed)
                  + "\n\nRemove it in Stage files.", "warning")
            st.session_state.pop("fr_data", None)
            bump("fr_gen")
            st.rerun()
        names = ", ".join(dict.fromkeys(x[1].split("/")[-1] for x in p["copies"]))
        _done_and_reload(f"Revoked {p['name']}" + (f" and removed {len(p['copies'])} stage file(s): {names}."
                                                    if p["copies"] else "."))


def _ask_revoke(f: dict) -> None:
    rel = stage_relative_path(f["STAGE_PATH"])
    copies = []
    if rel:
        with st.spinner("Looking for the file in the landing and quarantine stages..."):
            copies = stg.find_with_twin(LIVE_STAGES, rel)
            for extra in svc.stage_copies(int(f["DETAIL_ID"])):
                copies.extend(stg.find_with_twin(LIVE_STAGES, extra))
    target = revoke_target(f["FILE_STATUS"])
    where = ("\n\nThese stage files are removed too, so the pipeline does not load them again:\n"
             + "\n".join(f"- {s}: {p}" for s, p in copies)) if copies else \
        ("\n\nIt is not in the landing or quarantine stage, so no stage file is removed." if rel else "")
    ask("revoke", f"Revoke {f['CURRENT_FILE_NAME']}?",
        f"It goes back to Pending ({f['FILE_STATUS']} -> {target}); the SFTP ingestion service "
        f"restores the file.{where}", "Revoke", warn=True,
        id=int(f["DETAIL_ID"]), folder=int(f["FOLDER_ID"]), status=str(f["FILE_STATUS"]),
        target=target, name=str(f["CURRENT_FILE_NAME"]), copies=copies)


# -- File patterns -----------------------------------------------------------------------------

def _patterns(d: dict) -> None:
    rows = d["patterns"]
    st.markdown('<div class="note">Each pattern is a file name with its numbers masked, over every '
                'month of this client. Send a pattern to the client its files are for, and they are '
                'staged under that client when approved, this month and every later one.</div>',
                unsafe_allow_html=True)
    if d["pattern_note"]:
        st.warning(d["pattern_note"])
    if not rows:
        st.caption("This client has no files yet.")
        return
    df = pd.DataFrame([{"Enable": r.enable, "Pattern": r.pattern, "Files": r.count,
                        "Pending": r.pending, "Loaded": r.loaded, "Months": r.months,
                        "Goes to": r.route_text, "Routed by": r.route_by} for r in rows])
    event = st.dataframe(df, hide_index=True, use_container_width=True, on_select="rerun",
                         selection_mode="single-row", key=f"fr_pat_{gen('fr_gen')}",
                         column_config={"Pattern": st.column_config.TextColumn(width="large")})
    row = rows[event.selection.rows[0]] if event.selection.rows else None
    if row is None:
        st.caption("Select a pattern, then the client its files are for.")
    else:
        st.markdown(f"**{row.pattern}**: {row.count} file(s), {row.pending} pending. "
                    f"Goes to: {row.route_text}.")
        targets = d["related"].get(row.enable.upper(), [])
        if not targets:
            st.info(f"No client is registered for {row.enable} under {d['client_name']}: onboard "
                    "the client (or its second client) first.")
        else:
            routed = {t.client_id.upper() for t in (row.route.route.targets if row.route else ())}
            default = next((i for i, t in enumerate(targets) if t.client_id.upper() not in routed), 0)
            c1, c2, c3 = st.columns([5, 2, 2])
            pick = c1.selectbox("Send to", list(range(len(targets))), index=default,
                                key=f"fr_send_{gen('fr_gen')}_{row.enable}_{row.pattern}",
                                format_func=lambda i: f"{targets[i].client_id}  (feed {targets[i].feed})")
            if c2.button("Send to client", type="primary", use_container_width=True):
                t = targets[pick]
                existing = row.route.route if row.route else None
                today = existing.text if existing else "the folder they go to today"
                ask("send", f"Send {row.pattern} to {t.client_id}?",
                    f"Its {row.count} file(s) ({row.pending} pending), and every later file named "
                    f"like it, are staged under {t.client_id} (feed {t.feed}) once approved.\n\n"
                    f"**Move**: they go to {t.client_id} only"
                    + ("." if existing is None else f", instead of {existing.text}.") + "\n\n"
                    f"**Copy**: they go to {t.client_id} and still to {today}; each copy loads as "
                    "its own file.\n\nFiles already staged stay where they are: revoke them and "
                    "approve them again to stage them under the new client.",
                    "Move", alt="Copy", enable=row.enable, pattern=row.pattern,
                    target=(t.client_id, t.feed))
            if row.route is not None and c3.button("Remove route", use_container_width=True):
                quarantine = row.unplaced or len(d["related"].get(row.enable.upper(), [])) > 1
                ask("unroute", f"Remove the route of {row.pattern}?",
                    f"Its files stop going to {row.route.route.text}: files approved after this are "
                    "staged where the stage upload puts them without a route."
                    + (f" {row.enable} is registered under several clients, so they will be "
                       "quarantined." if quarantine else ""),
                    "Remove route", warn=True, key=row.route.config_key)

    choice, p = confirm_box("send")
    if choice in ("ok", "alt"):
        from utils.intake_rules import RouteTarget
        t = RouteTarget(*p["target"])
        stored = next((r for r in rows if r.enable == p["enable"] and r.pattern == p["pattern"]), None)
        existing = stored.route.route if stored and stored.route else None
        route = route_move(p["pattern"], t, me()) if choice == "ok" else \
            route_copy(existing, p["pattern"], t, me())
        try:
            ok, why = svc.save_route(d["client_id"], p["enable"], route, me())
        except Exception as e:  # noqa: BLE001
            ok, why = False, str(e)
        if ok:
            _done_and_reload(f"{p['pattern']} now goes to {route.text}.")
        st.error(f"The route was not saved: {why}")
    choice, p = confirm_box("unroute")
    if choice == "ok":
        try:
            ok, why = svc.remove_route(p["key"])
        except Exception as e:  # noqa: BLE001
            ok, why = False, str(e)
        if ok:
            _done_and_reload("The route was removed.")
        st.error(f"The route was not removed: {why}")
