"""下线主监控组件，检查两条备用入口和停机期间的新业务流水，最后恢复。"""
from check import compose,client,get
from monitor import until,save,now
from monitor import get as http
import json,time

first=["grafana","prometheus","alertmanager","otel1","tempo1","loki1"]
def probe(secondary):
    result={}
    for port,path,name in [(3411,"/api/health","grafana"),(3412,"/api/health","grafana"),
                  (9411,"/api/v1/query?query=up","prometheus"),(9413,"/api/v1/query?query=up","prometheus"),
                  (9412,"/api/v2/status","alertmanager"),(9414,"/api/v2/status","alertmanager")]:
        with client.open(f'http://127.0.0.1:{port}'+path,timeout=6) as r:
            node=r.headers.get("X-Swap-Upstream")
            if node!=name+("2" if secondary else ""):return
            d=json.load(r)
            if name=="grafana" and d["database"]!="ok":return
            if name=="prometheus" and len(d["data"]["result"])<30:return
            if name=="alertmanager" and d["cluster"]["status"]!="ready":return
            result[port]=node
    return result

def run():
    if not __debug__:raise RuntimeError("请保留断言")
    if len(compose("config","--services").splitlines())!=64:raise RuntimeError("完整监控演练需要先启用 ha 配置")
    report={"at":now(),"stopped":first,"before":until(lambda:probe(False),"both entry points ready")}
    assert len(http(9412,"/api/v2/status")["cluster"]["peers"])==2
    start=time.monotonic()
    try:
        compose("stop","-t","10",*first)
        report["secondary"]=until(lambda:probe(True),"both routes switched")
        report["observedSecondsIncludingStop"]=round(time.monotonic()-start,2)
        s=get()
        report["online"]=s["fleet"]["connected"]
        report["startTotal"]=s["total"]
        assert report["online"]>0 and s["speed"]>0
        time.sleep(6)
        fresh=until(lambda: get() if get()["total"]>report["startTotal"] else None,"fresh station reports")
        key=fresh["recent"][0]["sequence"]
        def trace():
            item=get("track/"+key)
            spans=[s["name"] for b in (item.get("tempo") or {}).get("batches",[]) for g in b.get("scopeSpans",[]) for s in g["spans"]]
            logs=[line[1] for g in (item.get("loki") or {}).get("data",{}).get("result",[]) for line in g["values"]]
            if {"mqtt.publish","postgres.commit","station.receipt"}<=set(spans) and any(key in l for l in logs):
                return {"id":key,"stages":spans,"logs":len(logs)}
        report["example"]=until(trace,"OTLP to secondary Tempo + Loki",65)
        report["endTotal"]=get()["total"]
    finally:
        compose("start",*first)
    report["restored"]=until(lambda:probe(False),"primary routing restored")
    until(lambda:len(http(9412,"/api/v2/status")["cluster"]["peers"])==2,"both Alertmanager peers")
    report["passed"]=True
    save("failover",report)
if __name__=="__main__":run()
