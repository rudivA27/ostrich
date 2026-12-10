"""Python access to the Ostrich historian.

>>> import ostrich
>>> ost = ostrich.connect("host=ostrich-srv dbname=ostrich user=analyst password=...")
>>> df = ost.history(["Line2.Flow", "Line2.Temp"], "2026-01-01", "2026-01-02")

>>> ost.report(["Line2.Flow"], "2026-01-01", "2027-01-01", level="1d")      # daily, with corrections
>>> ost.aggregate(["Line2.Temp"], "2026-12-01", "2026-12-02", "15m")        # time-weighted, any interval
>>> ost.interpolated(["Line2.Temp"], "2026-12-01", "2026-12-01 01:00", "1m")
>>> ost.totalise("Line2.Tonnes", "2026-01-01", "now")

Times without a zone are read as UTC. Ask your administrator for a SQL login
(My account > SQL, Python and Power BI access in the Ostrich web interface).
"""

from __future__ import annotations

from datetime import datetime
from typing import Iterable

import pandas as pd
import psycopg

__all__ = ["connect", "Historian"]

_SHORT_UNITS = {"s": "seconds", "sec": "seconds", "m": "minutes", "min": "minutes", "h": "hours",
                "hr": "hours", "d": "days", "w": "weeks", "mo": "months", "y": "years"}
__version__ = "0.3.0"


def connect(conninfo: str) -> "Historian":
    """Connect to an Ostrich database with a libpq connection string or URL."""
    return Historian(psycopg.connect(conninfo, autocommit=True))


class Historian:
    def __init__(self, conn: psycopg.Connection):
        self._conn = conn

    def close(self) -> None:
        self._conn.close()

    def __enter__(self) -> "Historian":
        return self

    def __exit__(self, *exc) -> None:
        self.close()

    def tags(self, pattern: str = "%") -> pd.DataFrame:
        """Tags whose name matches a SQL LIKE pattern, e.g. 'Line2.%'."""
        sql = """
            SELECT tag_id, name, description, data_type, signal_type, unit, area, enabled
            FROM ostrich.tag WHERE name LIKE %s ORDER BY name
        """
        with self._conn.cursor() as cur:
            cur.execute(sql, (pattern,))
            cols = [c.name for c in cur.description]
            return pd.DataFrame(cur.fetchall(), columns=cols)

    def history(
        self,
        tags: Iterable[str],
        start: datetime | str,
        end: datetime | str,
        good_only: bool = False,
    ) -> pd.DataFrame:
        """Raw stored values for the given tag names between start (inclusive) and end (exclusive).

        Returns a long DataFrame with columns tag, ts, value, quality, quality_class.
        Times without a zone are read as UTC.
        """
        names = list(tags)
        sql = """
            SELECT tag, ts, value, quality, quality_class
            FROM ostrich.v_value
            WHERE tag = ANY(%s) AND ts >= %s AND ts < %s
        """
        if good_only:
            sql += " AND quality_class = 'Good'"
        sql += " ORDER BY tag, ts"
        with self._conn.cursor() as cur:
            cur.execute(sql, (names, _utc(start), _utc(end)))
            cols = [c.name for c in cur.description]
            return pd.DataFrame(cur.fetchall(), columns=cols)


    def _frame(self, sql: str, params: tuple) -> pd.DataFrame:
        with self._conn.cursor() as cur:
            cur.execute(sql, params)
            cols = [c.name for c in cur.description]
            return pd.DataFrame(cur.fetchall(), columns=cols)

    def interpolated(self, tags: Iterable[str], start, end, step: str = "1m") -> pd.DataFrame:
        """Values at every step (e.g. "1m", "15 minutes"): interpolated for analogue tags, held for
        step tags. Columns tag, ts, value, good."""
        return self._frame("SELECT * FROM ostrich.interpolated(%s, %s, %s, %s::interval)",
                           (list(tags), _utc(start), _utc(end), _interval(step)))

    def snapshot(self, tags: Iterable[str], at="now") -> pd.DataFrame:
        """Value of each tag at one moment (default now)."""
        return self._frame("SELECT * FROM ostrich.snapshot(%s, %s)", (list(tags), _utc(at)))

    def aggregate(self, tags: Iterable[str], start, end, interval: str = "1h") -> pd.DataFrame:
        """Calculated rollups for any interval ("5m", "1h", "1d", "1mo"): time-weighted average,
        min, max, first, last, counts, good seconds and total. Daily and longer buckets follow the
        site's time zone and production day."""
        return self._frame("SELECT * FROM ostrich.aggregate(%s, %s, %s, %s::interval)",
                           (list(tags), _utc(start), _utc(end), _interval(interval)))

    def report(self, tags: Iterable[str], start, end, level: str = "1d", layer: str = "reported") -> pd.DataFrame:
        """Hourly ("1h") or daily ("1d") rollups. layer="reported" includes corrections by Rollup
        editors (is_edited tells which); layer="calculated" is straight from the raw data."""
        return self._frame("SELECT * FROM ostrich.report(%s, %s, %s, %s, %s)",
                           (list(tags), _utc(start), _utc(end), level, layer))

    def totalise(self, tag: str, start, end="now") -> float | None:
        """Counter increase, or integral of a rate (m3/h -> m3), between two times."""
        with self._conn.cursor() as cur:
            cur.execute("SELECT ostrich.totalise(%s, %s, %s)", (tag, _utc(start), _utc(end)))
            return cur.fetchone()[0]

    def edits(self, tag_pattern: str = "%") -> pd.DataFrame:
        """Every version of every rollup correction (who, when, why, old and new values)."""
        return self._frame("SELECT * FROM ostrich.v_rollup_edit WHERE tag LIKE %s ORDER BY edit_id", (tag_pattern,))


def _interval(text: str) -> str:
    text = text.strip()
    import re
    m = re.fullmatch(r"(\d+(?:\.\d+)?)\s*(s|sec|m|min|h|hr|d|w|mo|y)", text, re.IGNORECASE)
    return f"{m.group(1)} {_SHORT_UNITS[m.group(2).lower()]}" if m else text


def _utc(t: datetime | str) -> pd.Timestamp:
    if isinstance(t, str) and t.strip().lower() == "now":
        return pd.Timestamp.now(tz="UTC")
    ts = pd.Timestamp(t)
    return ts.tz_localize("UTC") if ts.tzinfo is None else ts.tz_convert("UTC")
