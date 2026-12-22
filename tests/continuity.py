"""只采样业务数据，最后短暂停止生成来对齐日常账本。"""
from scale import TOTAL
import datetime, json, time
from pathlib import Path
from check import get, control, stable, wait, restore_speed, primary
from audit import sql
from sites import edge

def boundary(label):
    # 站端实时采样与不同大屏副本的秒级快照可能错位。先暂停生成，对照主库，
    # 再检查大屏已追平，且两次直接读到的站端计数一致。
    control("speed",0)
    def drained(s):
        return stable(s) and s["speed"]==0 and s["cache"]
    wait(drained,label+" drain",170)
    for _ in range(6):
        first=edge()
        if first["pending"]!=0:
            time.sleep(1)
            continue
        total=int(sql(primary(),"SELECT count(*) FROM swaps"))
        wait(lambda s:drained(s) and s["total"]>=total,label+" board catch-up",45)
        second=edge()
        if second["pending"]==0 and all(first[k]==second[k] for k in ("generated","confirmed")):
            if int(sql(primary(),"SELECT count(*) FROM swaps"))==total and get()["total"]==total:
                return second,total
        time.sleep(1)
    raise RuntimeError(label+" could not establish a consistent boundary")

def check():
    report=dict(at=datetime.datetime.now(datetime.timezone.utc).isoformat(),samples=[])
    before,base=boundary("initial")
    report.update(before=before,base=base)
    control("speed",1)
    wait(lambda s:s["speed"]==1,"daily reporting")
    started=time.monotonic()
    while time.monotonic()-started<45:
        try:
            report["samples"].append(dict(seconds=round(time.monotonic()-started,2),**edge()))
        except (OSError,ValueError):
            report['unavailable']=report.get('unavailable',0)+1
        time.sleep(1)
    after,end=boundary("final")
    report.update(after=after,end=end)
    delta=report["delta"]=end-base
    report["passed"]=delta==after["confirmed"]-before["confirmed"]==after["generated"]-before["generated"] and delta>0 and after["pending"]==0
    report["minOnline"]=min(s["connected"] for s in report["samples"])
    print("events",delta,"minimum connected",report["minOnline"],"pending",after["pending"],"missed",report.get('unavailable',0))
    Path("reports/continuity.json").write_text(json.dumps(report,indent=2)+"\n")
    if not report["passed"]:raise RuntimeError("daily ledger mismatch")

if __name__=="__main__":
    # 站组状态缺失时快照可能把倍速显示为 0。只从四组全在线的快照保存原速。
    speed=wait(lambda s:s["fleet"]["connected"]==TOTAL and
               all(n["reachable"] for n in s["topology"]["fleets"]),
               "all fleets reachable before saving speed",90)["speed"]
    print("original speed",speed,flush=True)
    try:check()
    finally:restore_speed(speed)
