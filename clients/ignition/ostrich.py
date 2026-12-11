# Ignition project library script "ostrich" (Designer > Project Browser > Scripting > Project Library,
# new script named ostrich). Ignition 8.1+. See docs/ignition.md.
#
#   pivot(ds)                  long rows (tag, t_stamp, value) from the Ostrich/InterpolatedMany named
#                              query -> t_stamp + one column per tag, for chart series
#   interpolated(tag, hours)   same data as the Ostrich/Interpolated named query, over the REST API
#   history(tag, hours)        raw stored values over the REST API
#
# The REST functions need no database connection, only an API key (Ostrich > Administrator > API keys).

from java.util import Date
from java.lang import Double, String, Class, Object
from java.time import Instant
from java.text import SimpleDateFormat
from java.util import TimeZone
from jarray import array
from com.inductiveautomation.ignition.common.util import DatasetBuilder

OSTRICH_URL = "http://192.168.2.57:5080"
API_KEY = "ost_PASTE_YOUR_KEY_HERE"   # only for the REST functions; role Viewer is enough

def _dataset(names, rows):
	b = DatasetBuilder.newBuilder()
	b.colNames(array(names, String))
	b.colTypes(array([Date] + [Double] * (len(names) - 1), Class))
	for r in rows:
		b.addRow(array(r, Object))
	return b.build()


def pivot(ds):
	"""(tag, t_stamp, value) rows -> t_stamp plus one value column per tag, in first-seen tag order."""
	tags = []
	byTime = {}
	for r in system.dataset.toPyDataSet(ds):
		tag = r["tag"]
		if tag not in tags:
			tags.append(tag)
		ms = r["t_stamp"].getTime()
		byTime.setdefault(ms, {})[tag] = r["value"]
	rows = []
	for ms in sorted(byTime.keys()):
		vals = byTime[ms]
		rows.append([Date(ms)] + [vals.get(t) for t in tags])
	return _dataset(["t_stamp"] + tags, rows)

# --- REST API (no database connection needed) -------------------------------------------------

_client = None

def _get(path, params):
	global _client
	if _client is None:
		_client = system.net.httpClient(timeout=20000)
	resp = _client.get(OSTRICH_URL + path, params=params, headers={"Authorization": "Bearer " + API_KEY})
	if not resp.good:
		raise Exception("Ostrich %s %s: %s" % (path, resp.statusCode, resp.text))
	return resp.json

def _iso(d):
	f = SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'")
	f.setTimeZone(TimeZone.getTimeZone("UTC"))
	return f.format(d)

def _range(hours):
	end = system.date.now()
	return _iso(system.date.addHours(end, -int(hours))), _iso(end)

def interpolated(tag, hours=4, step="10s", column="value"):
	"""One value every `step` for the last `hours`; bad quality gives a gap (None)."""
	start, end = _range(hours)
	rows = _get("/api/v1/interpolated", {"tags": tag, "from": start, "to": end, "step": step})
	return _dataset(["t_stamp", column],
		[[Date(Instant.parse(r["ts"]).toEpochMilli()), r["value"] if r["good"] else None] for r in rows])

def history(tag, hours=4, column="value"):
	"""Stored (raw, lossless) values for the last `hours`."""
	start, end = _range(hours)
	rows = _get("/api/v1/history", {"tags": tag, "from": start, "to": end})
	return _dataset(["t_stamp", column],
		[[Date(Instant.parse(r["ts"]).toEpochMilli()), r["value"]] for r in rows])
