"""
utils/config.py
Single source of truth for Snowflake database / schema names.

Nothing in this app hardcodes a database or schema. Values are resolved once, at
import time, with this precedence:

    1. OS environment variables            (SNOWFLAKE_DATABASE / SNOWFLAKE_SCHEMA)
    2. a .env file next to this repo root  (same keys, KEY=VALUE per line)
    3. the active session's own context    (CURRENT_DATABASE() / CURRENT_SCHEMA())

(3) is what makes this work unchanged in Streamlit in Snowflake: a deployed app
runs in the database/schema declared in snowflake.yml, so the session already
knows where it lives and there is nothing to configure. (1) and (2) are for local
runs and for pointing a deployed app somewhere else without editing code.

Deliberately stdlib-only — the Snowflake conda channel used by environment.yml
does not carry python-dotenv, and adding a dependency here would break the SiS
deploy for no benefit.
"""

import os
from pathlib import Path


# ── .env loading ──────────────────────────────────────────────────────────────

# repo root = parent of the utils/ package
_REPO_ROOT = Path(__file__).resolve().parent.parent
_ENV_FILE = _REPO_ROOT / ".env"


def _parse_env_file(path: Path) -> dict:
    """Minimal KEY=VALUE parser. Ignores blanks, # comments, and `export ` prefixes.
    Strips one layer of matching single/double quotes from the value."""
    values = {}
    if not path.is_file():
        return values

    for raw in path.read_text(encoding="utf-8-sig").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        if line.startswith("export "):
            line = line[len("export "):].lstrip()

        key, _, value = line.partition("=")
        key = key.strip()
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
            value = value[1:-1]
        if key:
            values[key] = value

    return values


_ENV_FILE_VALUES = _parse_env_file(_ENV_FILE)


def setting(name: str, default=None):
    """Read one setting: OS environment first, then .env, then `default`.

    An empty string counts as unset, so a commented-out or blank .env entry
    falls through to the next source rather than silently winning."""
    for source in (os.environ, _ENV_FILE_VALUES):
        value = source.get(name)
        if value is not None and value.strip():
            return value.strip()
    return default


# ── database / schema resolution ──────────────────────────────────────────────

_resolved = {"database": None, "schema": None}


def _session_context(session):
    """CURRENT_DATABASE()/CURRENT_SCHEMA() for the live session.

    Uses SQL rather than session.get_current_database(), which returns the
    identifier already quoted (`"MEDUIT_MDM"`) and would produce a malformed
    table reference when interpolated."""
    try:
        row = session.sql("SELECT CURRENT_DATABASE(), CURRENT_SCHEMA()").collect()[0]
        return row[0], row[1]
    except Exception:
        return None, None


def resolve(session) -> None:
    """Work out the database/schema once, given a live session.

    Called by utils.session.get_session() immediately after the session is
    created, so every later caller of database()/schema()/fq() gets a value that
    is already settled."""
    if _resolved["database"] and _resolved["schema"]:
        return

    database = setting("SNOWFLAKE_DATABASE")
    schema = setting("SNOWFLAKE_SCHEMA")

    if not database or not schema:
        ctx_database, ctx_schema = _session_context(session)
        database = database or ctx_database
        schema = schema or ctx_schema

    if not database or not schema:
        raise RuntimeError(
            "Could not determine the Snowflake database/schema.\n"
            "Set SNOWFLAKE_DATABASE and SNOWFLAKE_SCHEMA as environment variables "
            f"or in {_ENV_FILE}, or connect with a profile/session that has both "
            "set as its current context. See .env.example."
        )

    _resolved["database"] = database
    _resolved["schema"] = schema


def database() -> str:
    if not _resolved["database"]:
        raise RuntimeError("config.resolve(session) has not run yet.")
    return _resolved["database"]


def schema() -> str:
    if not _resolved["schema"]:
        raise RuntimeError("config.resolve(session) has not run yet.")
    return _resolved["schema"]


def fq(table: str = "") -> str:
    """Fully-qualified name: fq() -> 'DB.SCHEMA', fq('T') -> 'DB.SCHEMA.T'."""
    base = f"{database()}.{schema()}"
    return f"{base}.{table}" if table else base
