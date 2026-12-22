"""只操作 swappulse-v14。每项演练发一批真实全站消息，每次只停止一个基础服务节点。"""
from scale import TOTAL, PARTITIONS
import argparse, json, time, subprocess, pathlib, datetime, re
import check as api
from check import compose, get, control, stable, wait, ledger, primary, restore_speed

ROOT=pathlib.Path("reports")
ROOT.mkdir(exist_ok=True)
CASES={"postgres":"PostgreSQL","rabbit":"RabbitMQ","mqtt":"EMQX","redis":"Redis","etcd":"etcd"}

def group(ha, name):
    return next(g for g in ha["groups"] if g["name"]==name)

def await_ha(predicate,label,timeout=155):
    until=time.monotonic()+timeout
    last=None
    while time.monotonic()<until:
        try:
            h=get("ha")
            if predicate(h):
                print("PASS",label,flush=True)
                return h
            last=[(x["name"],x["detail"]) for x in h["groups"] if not x["ready"]]
        except OSError as err:
            last=str(err)
        time.sleep(1)
    raise RuntimeError((label,last))

def ready():
    return await_ha(lambda h:h["ready"] and all(n["up"] for g in h["groups"] for n in g["nodes"])
                    and group(h,"RabbitMQ")["detail"].count("3/3")==2,"all replicas ready",240)

def queues(host):
    # 认证在容器内完成，只返回队列成员信息。脚本不会输出管理密码。
    raw=compose("exec","-T",host,"sh","-ec",'''wget -qO- --header="Authorization: Basic $(printf "swaps:%s" "$RABBITMQ_DEFAULT_PASS"|base64)" http://127.0.0.1:15672/api/queues/%2F''')
    data=[{k:q.get(k) for k in ("name","type","leader","members","online")} for q in json.loads(raw) if q["name"].startswith("swap.completed.v14.")]
    assert len(data)==2 and all(q["type"]=="quorum" and len(q["members"])==3 for q in data),data
    return sorted(data,key=lambda x:x["name"])

def rc_owner(host):
    raw=compose("exec","-T",host,"redis-cli","--raw","cluster","nodes")
    slot=int(compose("exec","-T",host,"redis-cli","--raw","cluster","keyslot","swap:v14:frame:board1"))
    for line in raw.splitlines():
        fields=line.split()
        if "master" not in fields[2] or "fail" in fields[2]:continue
        for bounds in fields[8:]:
            ends=bounds.split("-")
            if ends[0].isdigit() and int(ends[0])<=slot<=int(ends[-1]):
                return fields[1].split(",")[1],slot
    raise RuntimeError("缓存槽尚未完成接管")

def etcd_leader(host):
    info=json.loads(compose("exec","-T",host,"etcdctl","--endpoints=http://127.0.0.1:2379",
                            "endpoint","status","-w","json"))[0]["Status"]
    nodes=json.loads(compose("exec","-T",host,"etcdctl","--endpoints=http://127.0.0.1:2379",
                             "member","list","-w","json"))["members"]
    return next(n["name"] for n in nodes if n["ID"]==info["leader"])

def alive(excluded,prefix):
    return next(prefix+str(i) for i in (1,2,3) if prefix+str(i)!=excluded)

def run_case(case):
    start_ha=ready()
    before=wait(lambda s:stable(s) and s["topology"]["canStart"] and s["speed"]==0,"stable before fault",160)
    original=primary()
    result={"case":case,"started":datetime.datetime.now(datetime.timezone.utc).isoformat(),
            "before":group(start_ha,CASES[case]),"primaryBefore":original,"beforeTotal":before["total"]}
    if case=="postgres":
        target=original
    elif case=="rabbit":
        result["queueBefore"]=queues("mq1")
        target=result["queueBefore"][0]["leader"].split("@")[1]
    elif case=="redis":
        target,result["slot"]=rc_owner("rc1")
    elif case=="etcd":
        target=etcd_leader("etcd1")
    else:
        target=max(group(start_ha,"EMQX")["nodes"],key=lambda n:int(n["role"].split()[0]))["name"]
    assert re.fullmatch(r'(pg|mq|broker|etcd)[123]|rc[1-6]',target)
    result["stopped"]=target
    print("FAULT",case,target,flush=True)
    # 数据库与消息队列先发令，确保待提交的记录经历切换。其他服务先停止再验证降级服务。
    paused=False
    plan=None
    try:
        if case in ("postgres","rabbit"):
            plan=control("burst")
            result["run"]=plan["run"]
            if case=="rabbit":
                # 发令前校验在线 Worker，发令后立即冻结消费以保留待取消息。
                paused=True
                compose("pause","worker0a","worker0c","worker1b","worker1c")
                q=wait(lambda s:s["pipe"]["queued"]>=8000,"quorum backlog observed",40)
                result["backlogBeforeStop"]=q["pipe"]["queued"]
            else:
                # 让四组读取持久化决定，再让原主库在首批业务上报时离线。
                time.sleep(1.4)
        start=time.perf_counter()
        compose("stop","-t","0",target)
        def down(h):
            g=group(h,CASES[case])
            if any(n["up"] and n["name"]==target for n in g["nodes"]):return False
            if case=="postgres":return any(n["role"]=="主库" and n["up"] and n["name"]!=target for n in g["nodes"]) and any(n["role"]=="同步备库" for n in g["nodes"])
            if case=="redis":return sum(n["role"]=="主分片" and n["up"] for n in g["nodes"])==3
            if case=="rabbit":return g["detail"].count("2/3")==2
            return sum(n["up"] for n in g["nodes"])==2
        during=await_ha(down,"degraded cluster serving")
        result["observedMs"]=round((time.perf_counter()-start)*1000,1)
        result["during"]=group(during,CASES[case])
        result["primaryDuring"]=primary()
        if case=="postgres":
            assert original!=result["primaryDuring"]
        elif case=="rabbit":
            result["queueDuring"]=queues(alive(target,"mq"))
            assert all(len(q["online"])==2 and q["leader"]!="rabbit@"+target for q in result["queueDuring"])
            compose("unpause","worker0a","worker0c","worker1b","worker1c")
            paused=False
        elif case=="redis":
            promoted,slot=rc_owner(alive(target,"rc"))
            assert target!=promoted and slot==result["slot"]
            result["slotOwnerDuring"]=promoted
            wait(lambda s:s["cache"],"Redis writes resumed")
        elif case=="etcd":
            result["leaderDuring"]=etcd_leader(alive(target,"etcd"))
            assert target!=result["leaderDuring"]
        elif case=="mqtt":
            wait(lambda s:stable(s) and s["topology"]["canStart"],"9873 clients reconnected",155)
            api.verify_tcp()
            result["tcpDuring"]=api.report["tcpPerFleet"]
        if plan is None:
            wait(lambda s:stable(s) and s["topology"]["canStart"],"ready to burst during outage",120)
            plan=control("burst")
            result["run"]=plan["run"]
        key=plan["run"]
        def done(s):
            t=s["fleet"]["test"]
            return (t and t["run"]==key and t["confirmed"]==TOTAL and t["published"]+t["failed"]==TOTAL
                and stable(s) and s["total"]==before["total"]+TOTAL)
        state=wait(done,"all 9873 receipts and no backlog",220)
        result["faultToCompletionMs"]=round((time.perf_counter()-start)*1000,1)
        result["ledger"]=d=get("batches/"+key)
        result["sql"]=sql=ledger(key)
        result["delta"]=state["total"]-before["total"]
        result["duplicateDelta"]=state["ignored"]-before["ignored"]
        result["test"]=state["fleet"]["test"]
        result["timingVerified"]=next(b["timingVerified"] for b in get("history") if b["run"]==key)
        assert d["stations"]==d["rows"]==d["uniqueIds"]==result["delta"]==TOTAL
        assert d["partitions"]==sql["partitions"]==PARTITIONS and d["gateways"]==sql["gateways"]
        assert sum(r["count"] for r in state["regions"])==state["today"]
        print("VERIFIED",case,key,result["observedMs"],result["faultToCompletionMs"],flush=True)
    finally:
        try:
            if paused: compose("unpause","worker0a","worker0c","worker1b","worker1c")
        finally:
            compose("start",target)
            if case=="redis":subprocess.run(["bash","ops/redis.sh"],check=True)
            (ROOT/(case+".json")).write_text(json.dumps(result,indent=2,ensure_ascii=False)+"\n")
    h=ready()
    wait(lambda s:stable(s) and s["cache"],"fully recovered",180)
    result["recovered"]=group(h,CASES[case])
    result["passed"]=True
    (ROOT/(case+".json")).write_text(json.dumps(result,indent=2,ensure_ascii=False)+"\n")

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("cases",nargs="+",choices=CASES)
    args=parser.parse_args()
    speed=get()["speed"]
    try:
        control("speed",0)
        for case in args.cases:run_case(case)
    finally:
        restore_speed(speed)
