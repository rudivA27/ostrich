"""Python access to the Ostrich historian.

>>> import ostrich
>>> ost = ostrich.connect("host=ostrich-srv dbname=ostrich user=analyst password=...")
>>> df = ost.history(["Line2.Flow", "Line2.Temp"], "2026-01-01", "2026-01-02")

Phase 0 provides raw history and tag lookup. Aggregates, interpolation and
rollups arrive with the historian SQL functions in phase 2.
"""

from __future__ import annotations

from datetime import datetime
from typing import Iterable

import pandas as pd
import psycopg

__all__ = ["connect", "Historian"]
__version__ = "0.1.0"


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


def _utc(t: datetime | str) -> pd.Timestamp:
    ts = pd.Timestamp(t)
    return ts.tz_localize("UTC") if ts.tzinfo is None else ts.tz_convert("UTC")
