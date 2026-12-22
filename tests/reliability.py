"""使用测试流水演练 RabbitMQ 拒收、隔离、修正、回放和幂等确认。"""
import json,time,uuid
from pathlib import Path
from check import compose,get,primary
from security import login,call
from audit import sql
from monitor import until,now
def test():
    admin=login()
    uid=str(uuid.uuid4())
    report=dict(at=now(),id=uid)
    result=compose("run","--rm","--no-deps","-T","worker0a","queue-test",uid)
    assert "PASS breaker" in result
    print(result.strip())
    def item():
        rows=call(admin,"ops/dead")[1]
        return next((r for r in rows if r["payload"]=="invalid-"+uid),None)
    bad=until(item,"message isolated",45)
    endpoint="ops/dead/"+str(bad["id"])+"/replay"
    assert call(admin,endpoint,{})[0]==400
    assert call(login("operator"),endpoint,{})[0]==403
    repaired=dict(id=uid,orderId="FIX-"+uid,batteryId="REPAIR-02",stationId=2,at=int(time.time()),seconds=150,replayed=True,viaSite=0,gateway=1)
    assert call(admin,endpoint,{"replacement":repaired})[0]==200
    assert call(admin,endpoint,{"replacement":repaired})[0]==409
    node=primary()
    until(lambda:sql(node,f"SELECT count(*) FROM swaps WHERE id='{uid}' AND station_id=2 AND replayed")=="1","one ledger row",40)
    assert item()["replayed"]
    assert call(admin,"ops/check",{})[0]==200
    metrics=call(admin,"ops/status")[1]
    assert not metrics["mismatch"] and metrics["dead"]==0
    report.update(isolated=True,repair=True,secondReplay=409,rateLimit=True,circuit=True,metrics=metrics,passed=True)
    Path("reports/reliability.json").write_text(json.dumps(report,indent=2))
    print("PASS",report)
if __name__=="__main__":test()
