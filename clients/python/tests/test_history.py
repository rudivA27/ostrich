"""Integration test: needs OSTRICH_TEST_DB pointing at a migrated Ostrich database."""

import os
from datetime import datetime, timedelta, timezone

import pytest

import ostrich

DSN = os.environ.get("OSTRICH_TEST_DB")
pytestmark = pytest.mark.skipif(not DSN, reason="set OSTRICH_TEST_DB to run")


def test_history_returns_stored_values_in_order():
    with ostrich.connect(DSN) as ost, ost._conn.cursor() as cur:
        cur.execute("INSERT INTO ostrich.source (name, kind) VALUES ('pytest', 'loadgen') ON CONFLICT DO NOTHING")
        cur.execute(
            """INSERT INTO ostrich.tag (name, data_type, signal_type, source_id, source_addr)
               SELECT 'PyTest.Flow', 'double', 'process', source_id, 'x' FROM ostrich.source WHERE name = 'pytest'
               ON CONFLICT (name) DO NOTHING"""
        )
        t0 = datetime(2025, 6, 1, tzinfo=timezone.utc)
        cur.executemany(
            """INSERT INTO ostrich.tag_value (tag_id, ts, value_double, quality)
               SELECT tag_id, %s, %s, 0 FROM ostrich.tag WHERE name = 'PyTest.Flow'
               ON CONFLICT DO NOTHING""",
            [(t0 + timedelta(seconds=i), float(i)) for i in range(10)],
        )

        df = ost.history(["PyTest.Flow"], "2025-06-01", "2025-06-01 00:00:05")
        assert list(df["value"]) == [0.0, 1.0, 2.0, 3.0, 4.0]
        assert set(df["quality_class"]) == {"Good"}
        assert "PyTest.Flow" in set(ost.tags("PyTest.%")["name"])


def test_rollups_reports_and_totals():
    with ostrich.connect(DSN) as ost, ost._conn.cursor() as cur:
        cur.execute("INSERT INTO ostrich.source (name, kind) VALUES ('pytest', 'loadgen') ON CONFLICT DO NOTHING")
        cur.execute(
            """INSERT INTO ostrich.tag (name, data_type, signal_type, unit, source_id, source_addr)
               SELECT 'PyTest.Rate', 'double', 'process', 'm3/h', source_id, 'r' FROM ostrich.source WHERE name = 'pytest'
               ON CONFLICT (name) DO NOTHING"""
        )
        t0 = datetime(2025, 7, 1, tzinfo=timezone.utc)
        # 60 m3/h for two hours, stored every 10 minutes.
        cur.executemany(
            """INSERT INTO ostrich.tag_value (tag_id, ts, value_double, quality)
               SELECT tag_id, %s, 60, 0 FROM ostrich.tag WHERE name = 'PyTest.Rate' ON CONFLICT DO NOTHING""",
            [(t0 + timedelta(minutes=10 * i),) for i in range(13)],
        )
        agg = ost.aggregate(["PyTest.Rate"], t0, t0 + timedelta(hours=2), "1h")
        assert list(agg["avg"]) == [60.0, 60.0]
        assert list(agg["total"]) == [60.0, 60.0]
        assert ost.totalise("PyTest.Rate", t0, t0 + timedelta(minutes=30)) == 30.0
        pts = ost.interpolated(["PyTest.Rate"], t0, t0 + timedelta(minutes=2), "1m")
        assert len(pts) == 3 and set(pts["value"]) == {60.0}
        cur.execute("SELECT ostrich.rollup_refresh('1h', %s, %s)", (t0, t0 + timedelta(hours=2)))
        rep = ost.report(["PyTest.Rate"], t0, t0 + timedelta(hours=2), level="1h")
        assert list(rep["total"]) == [60.0, 60.0] and not rep["is_edited"].any()
