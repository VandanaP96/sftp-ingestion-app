# SFTP Ingestion App

Meduit FACS MDM — SFTP File Ingestion & Curation  

---

## Overview

This repo contains the full SFTP ingestion curation layer:

| Component | Location |
|---|---|
| Snowflake schema (DDL) | `sql/V001__create_tables.sql` |
| Dev seed data | `sql/V002__seed_data.sql` |
| Streamlit review UI | `streamlit_app.py` |
| .NET scanner service | `dotnet/` |

---

## How it works

```
E: Drive (Windows Share)
        ↓
  .NET Scanner (dotnet/)
  Crawls organized\ folder tree
        ↓
  Snowflake — database.schema from config
  FILE_BATCH_HEADER / FOLDER / DETAIL
  FILE_STATUS = DISCOVERED
        ↓
  Streamlit UI (streamlit_app.py)
  SME bulk approves or rejects files
  FILE_STATUS = APPROVED / REJECTED
        ↓
  .NET Promotion Worker (dotnet/)
  Polls APPROVED rows
  PUTs file to Snowflake stage
  FILE_STATUS = INGESTED
```

---

## Configuration

**No database or schema name is hardcoded in the code.** Both are resolved by
`utils/config.py`, in this order:

1. Environment variables — `SNOWFLAKE_DATABASE` / `SNOWFLAKE_SCHEMA`
2. A `.env` file in the repo root (copy `.env.example`; `.env` is git-ignored)
3. The running session's own context — `CURRENT_DATABASE()` / `CURRENT_SCHEMA()`

(3) is why a deployed app needs no configuration at all: it runs in the database
and schema declared in `snowflake.yml`, so the session already knows where it
lives. (1) and (2) exist for local runs and for pointing a run at a different
schema without touching code.

---

## Running locally

The app is a Streamlit app, so it **must** be started through Streamlit.
`python streamlit_app.py` — and VS Code's "Run Python File" button, which does the
same thing — will always fail with `No default Session is found`, because there is
no Streamlit runtime and no Snowflake session.

### Step 1 — Install dependencies

```powershell
pip install -r requirements.txt
```

### Step 2 — Point it at a Snowflake connection

The simplest option reuses a profile the `snow` CLI already has, so no
credentials are copied into this repo:

```powershell
snow connection list          # see what profiles exist
Copy-Item .env.example .env   # then set SNOWFLAKE_CONNECTION=<profile name>
```

### Step 3 — Run it

```powershell
python -m streamlit run streamlit_app.py
```

Then open <http://localhost:8501>. In VS Code you can instead press **F5** and
pick **"Streamlit: SFTP File Review"** (`.vscode/launch.json`), which runs the
same command under the debugger.

> Use `python -m streamlit`, not a bare `streamlit`. `pip install --user` (which
> pip falls back to automatically when the Python install lives under
> `C:\Program Files`) puts `streamlit.exe` in
> `%APPDATA%\Python\Python3xx\Scripts`, which is usually **not** on PATH — a bare
> `streamlit` then fails with `CommandNotFoundException`. Going through
> `python -m` works regardless of PATH, and guarantees you get the Streamlit
> belonging to the interpreter you're actually running.

> **This app writes.** Approve / Reject / Rename issue real `UPDATE`s and move
> real files on the .NET side. Point `.env` at a dev schema before clicking
> anything.

---

## Deploying to Snowflake

```bash
snow streamlit deploy
```

`snowflake.yml` declares the target (`database`, `schema`, `query_warehouse`) and
the `additional_source_files` list. **If you add a module under `services/` or
`utils/`, add it to that list** — otherwise it deploys fine and fails at import
time in Snowflake.

---

## ⚠️ `sql/` is out of date

`sql/V001__create_tables.sql` and `V002__seed_data.sql` describe an earlier
schema (v1) in a different database. They lack `APPROVAL_STATUS`,
`RENAME_STATUS`, `FEED_NAME`, `FOLDER_LEVEL`, `CLIENT_ID`, `QUARANTINE_PATH`,
and the `CFG_CLIENT` / `CTL_LANDING_LOAD` tables the app reads.

**Do not run them against a live schema** — `V001` uses `CREATE OR REPLACE`,
which would drop the existing tables. The authoritative column list is the
`SELECT` in `services/snowflake_service.get_files()`. A `V003` capturing the
current schema has not been written yet.

---

## SQL Versioning Convention

| Version | Description |
|---|---|
| `V001__create_tables.sql` | Initial schema — all 4 tables |
| `V002__seed_data.sql` | Dev seed data simulating .NET scanner output |
| `V003__...` | Next change goes here |

New schema changes always get a new versioned file — never edit an existing one.

---
