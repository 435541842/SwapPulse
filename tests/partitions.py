"""V13 迁移前后数据、月界、归档后迟到写入、外部缺单与内部错账。"""
import json,time,datetime,uuid
from pathlib import Path
from audit import sql
from check import primary
from monitor import save,now
from orders import probe
from security import login,call

def run():
    node=primary()
    a=login()
    def query(q):return sql(node,q)
    # 新装 V14 不含历史 V12 表。随包报告只代表原始测试集群。
    legacy=query("SELECT to_regclass('public.swaps_v12_source') IS NOT NULL")=="t"
    original=query("SELECT id FROM swaps_v12_source ORDER BY id LIMIT 20").splitlines() if legacy else []
    if legacy:
        assert set(original)<=set(query("SELECT id FROM swaps").splitlines())
        assert query("SELECT count(*) FROM (SELECT * FROM swaps_v12_source EXCEPT SELECT * FROM swaps) x")=="0"
    assert query("SELECT relkind FROM pg_class WHERE oid='swaps'::regclass")=="p"
    token="BOUNDARY-"+uuid.uuid4().hex
    start=int(datetime.datetime.fromisoformat("2022-02-01T00:00:00+08:00").timestamp())
    def row(n,at):
        return dict(id=str(uuid.uuid4()),stationId=1,orderId=token+str(n),batteryId="PACK-001",outcome="completed",seconds=160,at=at)
    left,right,late=row(1,start-1),row(2,start),row(3,start-3600)
    assert probe([left,right])==[True,True]
    assert query(f"SELECT tableoid::regclass FROM swaps WHERE id='{right['id']}'")=="swaps_202202"
    parts=call(a,"ops/partitions")[1]
    assert call(a,f"ops/partitions/{parts[0]['month']}/archive",{})[0]==409
    if not next(r['cold'] for r in parts if r["month"]==202201):
        assert call(a,"ops/partitions/202201/archive",{})[0]==200
    assert call(a,"ops/partitions/202201/archive",{})[0]==409
    assert probe([late,dict(left,id=str(uuid.uuid4()))])==[True,True]
    assert query(f"SELECT count(*) FROM cold.swaps_202201 WHERE id IN ('{late['id']}','{left['id']}')")=="2"
    day=(start-1+28800)//86400
    def snapshot():
        return [dict(station=int(s),code=c,battery=b) for s,c,b in (r.split('|') for r in query(f"SELECT station,code,battery FROM swap_orders WHERE status='completed' AND (happened+28800)/86400={day} ORDER BY code").splitlines())]
    uri="ops/source/2022-01-31"
    def compare(items):
        assert call(a,uri,dict(reference=token,rows=items))[0]==200
        return call(a,uri)[1]
    actual=snapshot()
    modified=actual[2:]+[dict(actual[0],code=token+"UNREPORTED"),dict(actual[1],battery="WRONG")]
    diff=compare(modified)
    assert diff["differences"]==3 and {x["reason"] for x in diff["sample"]}=={"unexpected","missing","battery_mismatch"},diff
    assert compare(actual)["differences"]==0
    def verify():
        assert call(a,"ops/check",{})[0]==200
        return call(a,"ops/status")[1]
    assert not verify()["mismatch"]
    prior=query(f"SELECT checked FROM verified_days WHERE day={day}")
    assert not verify()["mismatch"]
    assert query(f"SELECT checked FROM verified_days WHERE day={day}")==prior
    # 在演示账本中注入一条汇总差异，finally 恢复原计数。
    query(f"UPDATE station_day SET n=n+1 WHERE day={day} AND station_id=1; INSERT INTO dirty_days VALUES ({day}) ON CONFLICT DO NOTHING")
    try:assert verify()["mismatch"]
    finally:query(f"UPDATE station_day SET n=n-1 WHERE day={day} AND station_id=1; INSERT INTO dirty_days VALUES ({day}) ON CONFLICT DO NOTHING")
    assert not verify()["mismatch"]
    plan=query(f"EXPLAIN SELECT id FROM swaps WHERE occurred>={start} and occurred<{start+86400}")
    assert 'swaps_202202' in plan and 'swaps_202201' not in plan
    save("v13",dict(at=now(),migrationChecked=legacy,before=original,monthBoundary=True,archiveLateArrival=True,unchangedDaySkipped=True,externalDifferences=diff,
        externalAfterCorrection=0,detectedInternalMismatch=True,corrected=True,plan=plan,passed=True))
    print("PASS V13 monthly partitions, pruning, cold late arrivals, independent and incremental reconciliation")
if __name__=="__main__":run()
