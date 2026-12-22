"""V14 网关卡顿演练。先提交一批全站订单，再暂停 B 的进程调度，首轮重试后恢复并查账。"""
from scale import TOTAL, PARTITIONS
import json
from pathlib import Path
import time
from check import get,wait,control,compose,stable,ledger,restore_speed


def run():
    before=wait(lambda s:stable(s) and s["topology"]["readyGateways"]==2
                and s["topology"]["canStart"] and s["speed"]==0,"idle and redundant")
    start=time.perf_counter_ns()
    plan=control("burst")
    key=plan["run"]
    result={"run":key}
    def current(s):
        t=s["fleet"]["test"]
        return t if t and t["run"]==key else None
    try:
        # 仅冻结测试容器。EMQX 此时仍可能选择 B，未获业务回执的站端会按原流水号重投。
        compose("pause","ingress1")
        stalled=wait(lambda s:current(s) and current(s)["retries"]>0 and s["topology"]["readyGateways"]==1
                   and 0 < current(s)["confirmed"] < TOTAL,"retry observed while B stalled",53)
        result["atStall"]={"test":current(stalled),"pending":stalled["pending"],
                           "rows":get("batches/"+key)["rows"]}
        print("stalled",result["atStall"],flush=True)
    finally:
        compose("unpause","ingress1")
    def settled(s):
        t=current(s)
        if not (t and t["confirmed"]==TOTAL and stable(s) and s["topology"]["readyGateways"]==2):
            return False
        published=s["pipe"]["published"]-before["pipe"]["published"]
        ignored=s["ignored"]-before["ignored"]
        # 卡顿的通道若在持久化前已失效，重试会成为第一次入账，数据库去重数可以为 0。
        return published==TOTAL+ignored and ignored>=0
    done=wait(settled,"all receipts, duplicates accounted and both gateways restored",140)
    result["hostObservedMs"]=round((time.perf_counter_ns()-start)/1000000,2)
    time.sleep(3)
    final=wait(settled,"accounting stable after drain")
    t=current(final)
    data=get("batches/"+key)
    accounting=ledger(key)
    result.update(client=t,ledger=data,sql=accounting,totalDelta=final["total"]-before["total"],
                  duplicateDelta=final["ignored"]-before["ignored"],
                  publishedDelta=final["pipe"]["published"]-before["pipe"]["published"])
    assert result["totalDelta"]==t["confirmed"]==data["stations"]==data["uniqueIds"]==data["rows"]==TOTAL
    assert data["gateways"]==accounting["gateways"] and data["partitions"]==PARTITIONS
    assert result["publishedDelta"]==result["duplicateDelta"]+TOTAL and t["retries"]>0
    archive=next(row for row in get("history") if row["run"]==key)
    assert archive["metrics"]==t and archive["rows"]==TOTAL
    result.update(passed=True,timingVerified=archive["timingVerified"])
    Path("reports").mkdir(exist_ok=True)
    Path("reports/stall.json").write_text(json.dumps(result,indent=2)+"\n")
    print("PASS",key,result["totalDelta"],result["duplicateDelta"],t["retries"])


if __name__=="__main__":
    speed=get()["speed"]
    try:
        control("speed",0)
        run()
    finally:
        restore_speed(speed)
