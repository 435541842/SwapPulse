"""V14 整机房演练。只使用本机 swappulse-v14 的机房标签，站端、负载均衡和其他项目均在停止范围之外。"""
from scale import TOTAL, PARTITIONS
import argparse, concurrent.futures, datetime, json, os, subprocess, time, urllib.error, urllib.request, uuid
import check as api
from check import wait, get, stable, control, primary, ledger
from ha import ready, group, queues, etcd_leader
from pathlib import Path

def docker(*args):
    env=os.environ.copy()
    env.pop("DOCKER_CONTEXT",None)
    if os.uname().sysname=="Darwin":
        env["DOCKER_HOST"]="unix://"+str(Path.home()/".colima/swappulse/docker.sock")
    return subprocess.check_output(["docker",*args],env=env,text=True).strip()

def domain(n):
    # 同时核对项目标签、服务白名单、运行状态和真实网络命名空间，避免仅按名字匹配。
    listing=docker("ps","-a","--no-trunc","--filter","label=com.docker.compose.project=swappulse-v14",
                   "--filter",f"label=swap.dc={n}","--format",'{{.Label "com.docker.compose.service"}} {{.ID}}')
    ids=dict(row.split() for row in listing.splitlines())
    expected={f"{k}{n}" for k in ("server","data","mqtt","edge","pg","etcd","mq","broker","rc","board")}
    expected|={f"rc{(n+1)%3+4}"}
    expected|={1:{"ingress0","worker0a"},2:{"ingress1","worker1b"},3:{"worker0c","worker1c"}}[n]
    if set(ids)!=expected or len(listing.splitlines())!=13:raise RuntimeError(("unexpected members",list(ids)))
    modes=docker("inspect","-f","{{.HostConfig.NetworkMode}}",*ids.values()).splitlines()
    for name,mode in zip(ids,modes):
        if name in {f"{k}{n}" for k in ("edge","server","mqtt","data")}: continue
        host="mqtt" if name.startswith("broker") else "data" if name.startswith(("pg","etcd","mq","rc")) else "server"
        if mode!="container:"+ids[host+str(n)]:raise RuntimeError(("wrong host",name,mode))
    # 独立检查容器的实际接线。入口不允许接到集群专网，站端不允许直接接入任一机房 LAN。
    expectedNets={f"edge{n}":{"stations",f"lan{n}"},f"server{n}":{"control","default",f"lan{n}"},
                  f"mqtt{n}":{"default",f"lan{n}"},f"data{n}":{"default"}}
    for i in range(4):expectedNets[f"fleet{i}"]={"stations","control"}
    for i in [1,2]:expectedNets[f"access{i}"]={"stations","web"}
    raw=docker("inspect","-f","{{json .NetworkSettings.Networks}}",*[f"swappulse-v14-{k}-1" for k in expectedNets])
    for name,line in zip(expectedNets,raw.splitlines()):
        if set(json.loads(line))!={"swappulse-v14_"+net for net in expectedNets[name]}:raise RuntimeError(("network mismatch",name))
    return ids

def states(ids):
    return docker("inspect","-f","{{.State.Running}}",*ids.values()).splitlines()

def restore(n,ids):
    print("RESTORE",n,flush=True)
    anchors=[ids[k+str(n)] for k in ("data","server","mqtt")]
    docker("start",*anchors)
    docker("start",*[v for v in ids.values() if v not in anchors])
    subprocess.run(["bash","ops/redis.sh"],check=True,timeout=245)
    ready()
    control("speed",0)
    wait(lambda s:stable(s) and s["topology"]["readyGateways"]==2 and s["cache"] and s["speed"]==0,"three sites restored",200)

def request(port,path="overview",op=None):
    req=urllib.request.Request((f"http://127.0.0.1:{port}" if op is None else f"https://127.0.0.1:{port+2}")+f"/api/{path}",
            data=None if op is None else json.dumps(op).encode(),headers={"Content-Type":"application/json",**(api.admin_headers() if op is not None else {})})
    try:
        with api.client.open(req,timeout=10) as r:
            return r.status,r.headers.get("X-Swap-Board"),json.load(r)
    except urllib.error.HTTPError as e:
        return e.code,e.headers.get("X-Swap-Board"),None

def race():
    ids=[str(uuid.uuid4()) for _ in range(2)]
    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        replies=list(pool.map(lambda i:request(5410+i,"simulation",{"action":"burst","requestId":ids[i]}),[0,1]))
    assert sorted(x[0] for x in replies)==[200,409],replies
    plan=next(x[2] for x in replies if x[0]==200)
    assert plan["run"] in ids
    return plan,[(x[0],x[1]) for x in replies]

def elapsed(start):return round(time.monotonic()-start,2)
def edge():
    e=get("edge")
    if e["groups"]!=4:raise OSError("站端遥测缺组")
    result={k:e[k] for k in ("board","generated","sent","confirmed","connected","pending","routes","standby",
                               "away","backupSent","backupConfirmed")}
    result["batchAttempts"]=sum(f["attempts"] for f in e["nodes"])
    result["batchReceipts"]=sum(f["confirmed"] for f in e["nodes"])
    return result

def routes_up():
    until=time.monotonic()+150
    while time.monotonic()<until:
        try:
            e=edge()
            if e["standby"]==[4,4,4] and e["connected"]==TOTAL and e["away"]==0 and e["routes"]==[3291,3291,3291]:return e
        except OSError:pass
        time.sleep(1)
    raise RuntimeError("备用连接或主连接尚未就绪")

def tcp_routes(excluded=None):
    # 用站端 Linux TCP 表和实际入口 IP 交叉检查，拒绝绕过机房入口的直连。
    peers=api.report["tcpDestinations"]
    counts=[0,0,0]
    for i in (1,2,3):
        if i==excluded:continue
        ip=docker("inspect","-f",'{{(index .NetworkSettings.Networks "swappulse-v14_stations").IPAddress}}',
                  f"swappulse-v14-edge{i}-1")
        counts[i-1]=peers.get(ip,0)
    assert sum(counts)==TOTAL and counts==edge()["routes"],(counts,peers)
    return counts

def verify(run,state):
    data=get("batches/"+run)
    sql=ledger(run)
    entry=next(x for x in get("history") if x["run"]==run)
    assert data["stations"]==data["rows"]==data["uniqueIds"]==entry["metrics"]["confirmed"]==TOTAL
    assert data["partitions"]==sql["partitions"]==PARTITIONS and data["gateways"]==sql["gateways"]
    assert state["fleet"]["test"]["run"]==run and state["fleet"]["test"]["confirmed"]==TOTAL
    return dict(ledger=data,sql=sql,timingVerified=entry["timingVerified"],test=state["fleet"]["test"])

def watch(n):
    base=Path(f".run/watch-{n}")
    for ext in (".ready",".json"):
        file=base.with_suffix(ext)
        if file.exists():file.unlink()
    p=subprocess.Popen(["node","tests/watch.cjs",str(n)])
    until=time.monotonic()+115
    while not base.with_suffix(".ready").exists():
        if p.poll()!=None or time.monotonic()>until:
            p.terminate()
            raise RuntimeError("浏览器尚未连接目标机房")
        time.sleep(.3)
    return p

def case(n,ui):
    initial=ready()
    ids=domain(n)
    assert states(ids)==["true"]*13
    before=wait(lambda s:stable(s) and s["speed"]==0 and s["topology"]["canStart"] and s["topology"]["readyGateways"]==2,"idle before site failure",160)
    measured=routes_up()
    report={"site":n,"networksChecked":True,"started":datetime.datetime.now(datetime.timezone.utc).isoformat(),"members":sorted(ids),
            "primaryBefore":primary(),"before":measured,"ledgerBefore":before["total"],"etcdBefore":etcd_leader("etcd1"),
            "queueBefore":queues("mq1"),"initial":initial["hosts"],"samples":[]}
    result=Path(f"reports/site-{n}.json")
    log=Path(f".run/site-{n}.json")
    print("SITE",n,"primary",report["primaryBefore"],flush=True)
    api.verify_tcp()
    report["tcpBeforeBySite"]=tcp_routes()
    watcher=watch(n) if ui else None
    stopped=False
    try:
        control("speed",5)
        wait(lambda s:s["speed"]==5,"continuous reporting enabled")
        plan,report["race"]=race()
        key=report["run"]=plan["run"]
        # 首发中途突然停掉整个机房，日常换电和回执重试继续执行。
        time.sleep(1.65)
        for attempt in range(10):
            report["atCut"]=edge()
            if report["atCut"]["batchAttempts"]>0 and report["atCut"]["batchReceipts"]<TOTAL:break
            time.sleep(.05)
        else:raise RuntimeError("未捕获在途批次")
        assert report["atCut"]["routes"][n-1]>0, "目标机房没有站点流量"
        assert report["atCut"]["generated"]-measured["generated"]>=TOTAL and report["atCut"]["pending"]>0, "故障前批次已完成，请重试"
        start=time.monotonic()
        stopped=True
        docker("stop","--time","0",*ids.values())
        assert states(ids)==["false"]*13
        report["offlineAt"]=elapsed(start)
        print("OFFLINE",n,report["offlineAt"],"s",report["atCut"],flush=True)
        workers=2 if n==3 else 3
        gates=2 if n==3 else 1
        def degraded(h):
            hosts=h["hosts"]
            return (not hosts[n-1]["reachable"] and sum(g["online"] for g in hosts)==14
                and group(h,"RabbitMQ")["detail"].count("2/3")==2
                and sum(x["role"]=="主库" for x in group(h,"PostgreSQL")["nodes"])==1
                and any(x["role"]=="同步备库" for x in group(h,"PostgreSQL")["nodes"])
                and sum(x["up"] and x["role"]=="主分片" for x in group(h,"Redis")["nodes"])==3)
        # 不使用数据库来判断站端有无继续上报。保留每次独立采样，记录短暂缺帧。
        until=start+180
        while time.monotonic()<until:
            try:
                e=edge()
                report["samples"].append(dict(seconds=elapsed(start),**e))
                h=get("ha")
                if degraded(h) and e["connected"]==sum(e["routes"])==TOTAL and e["routes"][n-1]==0 and e["standby"]==[0 if i==n else 4 for i in [1,2,3]] and len(report["samples"])>=8 and e["generated"]-report["samples"][0]["generated"]>20 and e["sent"]>report["samples"][0]["sent"]:
                    report["degraded"]=h
                    break
            except OSError:pass
            time.sleep(.8)
        else:raise RuntimeError(("waiting for takeover",get("ha"),edge()))
        report["observedSeconds"]=elapsed(start)
        print("DEGRADED",n,report["observedSeconds"],"s",flush=True)
        report["primaryDuring"]=primary()
        assert primary()!=f"pg{n}"
        survivor=1 if n!=1 else 2
        report["queueDuring"]=queues(f"mq{survivor}")
        assert all(len(q["online"])==2 and q["leader"]!=f"rabbit@mq{n}" for q in report["queueDuring"])
        report["etcdDuring"]=etcd_leader(f"etcd{survivor}")
        assert report["etcdDuring"]!=f"etcd{n}"
        # /api/edge 与逐容器读取 TCP 不是同一瞬间。保留抖动，一直等到两次连续精确满连。
        report["tcpChecks"]=[]
        consecutive=0
        until=time.monotonic()+100
        while time.monotonic()<until:
            try:
                api.verify_tcp()
                consecutive+=1
            except AssertionError:
                consecutive=0
            report["tcpChecks"].append(dict(seconds=elapsed(start),counts=api.report["tcpPerFleet"]))
            if consecutive==2:break
            time.sleep(1)
        assert consecutive==2,report["tcpChecks"]
        report["tcpDuring"]=api.report["tcpPerFleet"]
        report["tcpDuringBySite"]=tcp_routes(n)
        def settled(s,run):
            t=s["fleet"]["test"]
            return t and t["run"]==run and t["confirmed"]==TOTAL and s["pipe"]["workers"]==workers and s["topology"]["readyGateways"]==gates and s["cache"] and s["fleet"]["connected"]==TOTAL
        wait(lambda s:settled(s,key),"in-flight 9873 confirmed during outage",180)
        report["inflightObservedSeconds"]=elapsed(start)
        # 跨机房切换完成后单独取一段日常流量，排除把故障前的重发当作持续上报。
        report["steadyStart"]=dict(**edge(),seconds=elapsed(start))
        time.sleep(5)
        report["steadyEnd"]=dict(**edge(),seconds=elapsed(start))
        report["steadyDelta"]={k:report["steadyEnd"][k]-report["steadyStart"][k] for k in ("generated","sent","confirmed")}
        assert min(report["steadyDelta"].values())>0,report["steadyDelta"]
        control("speed",0)
        first=wait(lambda s:s["speed"]==0 and stable(s,workers) and s["topology"]["canStart"],"daily traffic settled",185)
        report["inFlight"]=verify(key,first)
        e=report["after"]=dict(**edge(),seconds=elapsed(start))
        report["delta"]=first["total"]-before["total"]
        report["daily"]=report["delta"]-TOTAL
        assert report["delta"]==e["generated"]-measured["generated"]==e["confirmed"]-measured["confirmed"] and report["daily"]>0,report["delta"]
        report["standbySent"]=e["backupSent"]-measured["backupSent"]
        report["standbyReceipts"]=e["backupConfirmed"]-measured["backupConfirmed"]
        assert report["standbySent"]>0, "未观测到备用上报"
        assert e["routes"][n-1]==0 and sum(e["routes"])==TOTAL and e["away"]>=3291
        code,via,repeated=request(5411,"simulation",{"action":"burst","requestId":key})
        assert code==200 and repeated==plan
        report["replayedThrough"]=via
        # 整机房仍离线，再从另一入口发一批新请求，独立确认剩余节点有持续服务能力。
        key2=str(uuid.uuid4())
        code,via,second=request(5411,"simulation",{"action":"burst","requestId":key2})
        assert code==200 and second["run"]==key2
        report["nextVia"]=via
        final=wait(lambda s:settled(s,key2) and stable(s,workers) and s["total"]==first["total"]+TOTAL,"second burst on two sites",170)
        report["fresh"]=verify(key2,final)
        end=report["end"]=dict(**edge(),seconds=elapsed(start))
        assert final["total"]-before["total"]==end["generated"]-measured["generated"]==end["confirmed"]-measured["confirmed"]
        assert end["pending"]==end["routes"][n-1]==0 and sum(end["routes"])==TOTAL
        assert states(ids)==["false"]*13
        report["ledgerAfter"]=final["total"]
        report["duplicateDelta"]=final["ignored"]-before["ignored"]
        report["downSeconds"]=elapsed(start)
        if watcher:
            assert watcher.wait(timeout=60)==0
            report["browser"]=json.loads(Path(f".run/watch-{n}.json").read_text())
        print("VERIFIED",n,report["daily"],report["observedSeconds"],report["inflightObservedSeconds"],flush=True)
    finally:
        log.write_text(json.dumps(report,ensure_ascii=False,indent=2))
        if watcher and watcher.poll()==None:watcher.terminate()
        if stopped:restore(n,ids)
    report["restored"]=get("ha")["hosts"]
    # 重新开启日常上报，观察三处入口恢复首选路由。回切期间不强制断开模拟器。
    control("speed",1)
    report["restoredRoutes"]=routes_up()
    control("speed",0)
    restored=wait(lambda s:s["speed"]==0 and stable(s) and s["cache"],"preferred sites restored",180)
    back=edge()
    report["duringRestore"]=restored["total"]-report["ledgerAfter"]
    assert report["duringRestore"]==back["confirmed"]-end["confirmed"]==back["generated"]-end["generated"]
    api.verify_tcp()
    report["tcpRestoredBySite"]=tcp_routes()
    report["passed"]=True
    result.write_text(json.dumps(report,ensure_ascii=False,indent=2)+"\n")

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("sites",nargs="*",type=int)
    parser.add_argument("--browser",action="store_true")
    opt=parser.parse_args()
    if not __debug__ or any(n not in (1,2,3) for n in opt.sites):parser.error("请使用默认 Python 模式，机房编号为 1、2、3")
    Path(".run").mkdir(exist_ok=True)
    Path("reports").mkdir(exist_ok=True)
    first=int(primary()[-1])
    order=opt.sites or [first]+[n for n in (1,2,3) if n!=first]
    speed=get()["speed"]
    try:
        control("speed",0)
        for n in order:case(n,opt.browser)
    finally:
        api.restore_speed(speed)
