"""
utils/session.py
One Snowpark session for the whole app, obtained the right way for wherever it runs.

- Streamlit in Snowflake: the platform already owns a session; we just take it.
- Local development:      build one from a `snow` CLI connection profile, or from
                          explicit environment variables.

Import this instead of calling get_active_session() directly. Calling it directly
is what makes the app impossible to run outside Snowflake — it raises
SnowparkSessionException("No default Session is found") the moment the module is
imported, before any Streamlit code has a chance to render an error.
"""

from snowflake.snowpark.context import get_active_session

from utils import config


_session = None


def _build_local_session():
    """Create a session for local development.

    Preferred path is SNOWFLAKE_CONNECTION — the name of a profile already
    defined in the `snow` CLI's config.toml, so credentials and key paths live
    where they already live and are never duplicated into this repo.

    The fallback path builds from discrete environment variables for
    environments (CI, a container) where no CLI profile exists.
    """
    from snowflake.snowpark import Session

    connection_name = config.setting("SNOWFLAKE_CONNECTION")
    if connection_name:
        return Session.builder.config("connection_name", connection_name).create()

    keys = {
        "account":       config.setting("SNOWFLAKE_ACCOUNT"),
        "user":          config.setting("SNOWFLAKE_USER"),
        "password":      config.setting("SNOWFLAKE_PASSWORD"),
        "private_key_file": config.setting("SNOWFLAKE_PRIVATE_KEY_FILE"),
        "private_key_file_pwd": config.setting("SNOWFLAKE_PRIVATE_KEY_PASSPHRASE"),
        "authenticator": config.setting("SNOWFLAKE_AUTHENTICATOR"),
        "role":          config.setting("SNOWFLAKE_ROLE"),
        "warehouse":     config.setting("SNOWFLAKE_WAREHOUSE"),
        "database":      config.setting("SNOWFLAKE_DATABASE"),
        "schema":        config.setting("SNOWFLAKE_SCHEMA"),
    }
    params = {k: v for k, v in keys.items() if v}

    if not params.get("account") or not params.get("user"):
        raise RuntimeError(
            "No Snowflake session available.\n\n"
            "Running inside Snowflake? This should never happen — report it.\n"
            "Running locally? Create a .env file (copy .env.example) and set either:\n"
            "  SNOWFLAKE_CONNECTION=<a profile name from `snow connection list`>\n"
            "or the full set of SNOWFLAKE_ACCOUNT / SNOWFLAKE_USER / credentials."
        )

    return Session.builder.configs(params).create()


def get_session():
    """Return the process-wide Snowpark session, creating it on first call.

    Also settles config.database()/config.schema() before returning, so callers
    can build fully-qualified table names immediately.
    """
    global _session
    if _session is not None:
        return _session

    try:
        _session = get_active_session()
    except Exception:
        _session = _build_local_session()

    config.resolve(_session)
    return _session
