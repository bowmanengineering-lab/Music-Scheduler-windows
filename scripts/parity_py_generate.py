"""Generate 2031-03-05 with the web backend's engine on a DB copy and dump the entries.
Usage: python py_generate.py DBPATH OUTCSV   (run with cwd = C:/craig/musicdirector/backend)"""
import os, sys, json
from datetime import date
db_path, out = sys.argv[1], sys.argv[2]
os.environ["MUSICDIRECTOR_DB"] = db_path
sys.path.insert(0, os.getcwd())
from app.database import SessionLocal
from app.models.station import Station
from app.models.schedule import ScheduleLog, ScheduleEntry
from app.scheduler.engine import generate_day, StationScope
from app.routers.schedule import _clock_map_for_date

db = SessionLocal()
st = db.query(Station).filter(Station.name == "Classic Rock").first()
from app.models.hierarchy import Market, Region
market = db.get(Market, st.market_id)
region = db.get(Region, market.region_id)
scope = StationScope(id=st.id, name=st.name, group_id=region.group_id)
day = date(2031, 3, 5)
old = db.query(ScheduleLog).filter(ScheduleLog.station_id == st.id, ScheduleLog.schedule_date == day).first()
if old:
    db.query(ScheduleEntry).filter(ScheduleEntry.log_id == old.id).delete()
    db.delete(old); db.commit()
clock_id, hour_map = _clock_map_for_date(day, db, st.id)
log, info = generate_day(db, scope, day, clock_id, hour_clock_map=hour_map)
db.commit()
print("info:", info.get("status"), info.get("message"))
entries = db.query(ScheduleEntry).filter(ScheduleEntry.log_id == log.id).order_by(ScheduleEntry.position).all()
with open(out, "w", encoding="utf-8") as f:
    f.write("hour,position,type,category_id,song_id,score,violations\n")
    for e in entries:
        viols = e.rule_violations or []
        rules = "|".join(sorted((v.get("rule") or "") for v in viols))
        f.write(f"{e.hour},{e.position},{e.clock_position_type or ''},{e.category_id or ''},{e.song_id or ''},{e.rotation_score},{rules}\n")
print("entries:", len(entries), "filled:", sum(1 for e in entries if e.song_id))
