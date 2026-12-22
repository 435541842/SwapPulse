"""校验真实 Prometheus 目标、Grafana、Tempo、Loki 和 Alertmanager，可选触发 B 网关故障。"""
from scale import TOTAL
import argparse,base64,datetime,json,time,urllib.parse as url,uuid
from pathlib import Path
import check, urllib.request
def now():return datetime.datetime.now(datetime.timezone.utc).isoformat()
def get(port,path):
    with check.client.open(f"http://127.0.0.1:{port}"+path,timeout=12) as r:return json.load(r)
def prom(expr):
    return get(9411,"/api/v1/query?query="+url.quote(expr))["data"]["result"]
def until(fn,label,timeout=100):
    deadline=time.monotonic()+timeout
    last=None
    while time.monotonic()<deadline:
        try:
            last=fn()
            if last:
                print("PASS",label,flush=True)
                return last
        except (OSError,ValueError,KeyError) as error:last=str(error)
        time.sleep(2)
    raise RuntimeError((label,str(last)[:180]))
def save(name,body):Path("reports/"+name+".json").write_text(json.dumps(body,ensure_ascii=False,indent=2)+"\n")
def fault():
    prev=get(5410,"/api/alerts")
    old={r["at"] for r in prev}
    def event(status):
        return next((a for a in get(5410,"/api/alerts") if a["at"] not in old and a["labels"]["alertname"]=="SwapGatewayDown" and a["labels"]["dc"]=="B" and a["status"]==status),None)
    report=dict(at=now())
    until(lambda:check.get()["topology"]["readyGateways"]==2,"both gateways")
    try:
        check.control("pauseGate")
        report["active"]=until(lambda:next((a for a in get(9412,"/api/v2/alerts") if a["labels"]["alertname"]=="SwapGatewayDown" and a["labels"]["dc"]=="B"),None),"Prometheus → Alertmanager")
        report["firing"]=until(lambda:event("firing"),"local webhook received firing",65)
    finally:check.control("resumeGate")
    report["resolved"]=until(lambda:event("resolved"),"local webhook received resolved",105)
    assert report["firing"]["fingerprint"]==report["resolved"]["fingerprint"]
    until(lambda:check.get()["topology"]["readyGateways"]==2,"both gateways restored")
    report["passed"]=True
    save("alerts",report)

def validate(key=None):
    nodes=len(check.compose("config","--services").splitlines())
    assert nodes in (60,64),nodes
    count=nodes-28
    def targets():
        info=get(9411,"/api/v1/targets")["data"]["activeTargets"]
        if len(info)==count and all(r["health"]=="up" for r in info):
            return sorted(r["labels"]["job"]+" "+r["labels"]["instance"] for r in info)
    report=dict(at=now(),targets=until(targets,f"all {count} targets"))
    report["rules"]=[r["name"] for g in get(9411,"/api/v1/rules")["data"]["groups"] for r in g["rules"] if r["health"]=="ok"]
    assert len(report["rules"])==13
    report["datasources"]={x["uid"]:x["name"] for x in get(3411,"/api/datasources")}
    assert set(report["datasources"])=={"prom","tempo","loki","alerts"}
    report["dashboards"]={}
    for name in ("swap-overview","swap-trace"):
        dashboard=get(3411,"/api/dashboards/uid/"+name)["dashboard"]
        report["dashboards"][name]=[p["title"] for p in dashboard["panels"]]
        for panel in dashboard["panels"]:
            if panel["datasource"]["uid"]=="tempo":
                assert panel["type"]=="traces" and panel["targets"][0]["queryType"]=="traceql"
            if panel["datasource"]["uid"]=="prom":
                for expr in panel["targets"]:prom(expr["expr"])
    queries={"online":"sum(swap_station_connections)","backup":"sum(swap_backup_connections)",
             "containers":"sum(swap_container_present)","pgPrimary":"sum(patroni_primary)",
             "gateways":"sum(swap_gateway_ready)","workers":"sum(swap_consumer_ready)"}
    expected={"online":TOTAL,"backup":12,"containers":nodes,"pgPrimary":1,"gateways":2,"workers":4}
    def stats():
        values={k:int(float(prom(q)[0]["value"][1])) for k,q in queries.items()}
        if values==expected:return values
    report["metrics"]=until(stats,"live application and cgroup metrics")
    # 选用已入库的正常日常流水，在同一条链路中查找其跨进程父子关系。
    key=key or check.get()["recent"][-1]["sequence"]
    required=["station.created","mqtt.publish","ingress.receive","rabbitmq.publish","rabbitmq.consume","postgres.commit","worker.ack","station.receipt","board.signalr"]
    def sample():
        d=check.get("track/"+key)
        spans=[s for b in (d["tempo"] or {}).get("batches",[]) for ss in b["scopeSpans"] for s in ss["spans"]]
        groups=(d["loki"] or {}).get("data",{}).get("result",[])
        if not set(required).issubset({s["name"] for s in spans}):return
        services={g["stream"]["service_name"] for g in groups}
        if services!={"swap-worker","swap-dashboard","swap-ingress","swap-fleet"}:return
        assert {base64.b64decode(s["traceId"]).hex() for s in spans}=={d["traceId"]}
        for parent,child in [*zip(required[:7],required[1:8]),("postgres.commit","board.signalr")]:
            assert any(s.get("parentSpanId")==p["spanId"] for s in spans if s["name"]==child for p in spans if p["name"]==parent),(parent,child)
        lines=[v[1] for g in groups for v in g["values"]]
        assert all(key in line and d["traceId"] in line for line in lines)
        report["trace"]={"id":key,"traceId":d["traceId"],"services":sorted(services),"names":[s["name"] for s in spans],"logs":len(lines)}
        return d
    sampleData=until(sample,"single swap in Tempo + Loki, correlated parents",65)
    save("trace",sampleData)
    assert check.get("track/"+key)["traceId"]==report["trace"]["traceId"]
    for uid,endpoint in [("tempo","/api/traces/"+sampleData["traceId"]),("loki","/loki/api/v1/labels"),("prom","/api/v1/query?query=up"),("alerts","/api/v2/status")]:
        # 按数据源代理的真实地址检查连接，避免只核对已保存的配置。
        req=urllib.request.Request("http://127.0.0.1:3411/api/datasources/proxy/uid/"+uid+endpoint,headers={"Accept":"application/json"})
        with check.client.open(req,timeout=12) as response:assert response.status==200 and response.read(16)
    report["passed"]=True
    save("monitor",report)
    print("PASS Grafana data sources, all PromQL, trace",key,flush=True)

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--alert",action="store_true",help="临时暂停 B 网关，检查触发和恢复")
    parser.add_argument("--sample",type=uuid.UUID,help="复查保留期内的日常换电流水 UUID")
    args=parser.parse_args()
    if not __debug__:parser.error("请保留 Python 断言")
    Path("reports").mkdir(exist_ok=True)
    if args.alert:fault()
    validate(str(args.sample) if args.sample else None)
