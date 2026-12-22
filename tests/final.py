"""在运行中的 V14 上检查已部署的各层。只创建临时观察员，不改变站点状态。"""
from scale import TOTAL
import sys,json,hashlib
from pathlib import Path
from users import create,otp,authenticate,apply
from check import admin_headers,compose,primary,wait
from audit import sql
from security import call,transport
from monitor import save,now

def run():
    if not __debug__:raise RuntimeError("需要 Python 断言")
    result=dict(at=now())
    viewer=create("viewer")
    code=otp(viewer[2])
    client=authenticate(transport(),viewer,code=code)
    authenticate(transport(),viewer,True,code=code)
    result["totpReuseDenied"]=True
    for path in ["ops/orders","ops/conflicts","ops/partitions","ops/source/2022-01-31"]:
        assert call(client,path)[0]==403
    assert call(client,"ops/status",port=5413)[0]==200
    apply(viewer[0],"disabled")
    assert call(client,"ops/status",port=5413)[0]==401
    result["disabledSessionDenied"]=True
    def ops(path,body=None):
        status,r=call(transport(),"ops/"+path,body,custom=admin_headers())
        assert status==200,(status,path)
        return r
    parts=ops("partitions")
    result["months"]=[p["month"] for p in parts]
    node=primary()
    result["partitions"]=int(sql(node,"SELECT count(*) FROM pg_inherits WHERE inhparent='public.swaps'::regclass"))
    assert result["partitions"]==len(parts)>=2
    if sql(node,"SELECT to_regclass('public.swaps_v12_source') IS NOT NULL")=="t":
        assert sql(node,"SELECT count(*) FROM (SELECT * FROM swaps_v12_source EXCEPT SELECT * FROM swaps) x")=="0"
        result["v12Preserved"]=int(sql(node,"SELECT count(*) FROM swaps_v12_source"))
    # 本次部署全过程的历史测试记录。换机重装时只读新账本，绝不借用旧报告作当前数据。
    if "--original" in sys.argv:
        prefix=json.loads(Path("reports/v12.json").read_text())["order"]
        assert ops("orders?station=1&order="+prefix)[0]["status"]=="completed"
        assert len(ops("conflicts"))>=3
        assert ops("source/2022-01-31")["differences"]==0
        assert result["v12Preserved"]==2
        archive=max(Path(".run/cold").glob("cold-202201-*.csv"))
        h=hashlib.sha256(archive.read_bytes()).hexdigest()
        assert archive.with_suffix(".sha256").read_text().split()[0]==h
        result.update(coldDigest=h,priorOrderVisible=True,externalDifferences=0)
    detail=sql(node,"""SELECT count(*) FROM swaps s LEFT JOIN swap_orders o ON o.event_id=s.id
       WHERE o.status IS DISTINCT FROM 'completed' OR s.station_id<>o.station OR s.occurred<>o.happened OR s.seconds<>o.duration""")
    assert detail=="0"
    result["invalidOrderLinks"]=0
    ops("check",{})
    status=ops("status")
    assert not status["mismatch"] and not status["dead"]
    result["reconciliation"]=status
    result["externalAlerts"]=ops("delivery")["external"]
    state=wait(lambda s:s["fleet"]["connected"]==TOTAL and s["topology"]["readyGateways"]==2 and s["pipe"]["workers"]==4 and s["pipe"]["queued"]==0,"V14 live",75)
    result["online"]=state["fleet"]["connected"]
    result["speed"]=state["speed"]
    active=set(compose("ps","--services","--status","running").split())
    assert set(compose("config","--services").split())==active
    result["containers"]=len(active)
    result["passed"]=True
    save("v14",result)
    print("PASS V14",result)
if __name__=="__main__":run()
