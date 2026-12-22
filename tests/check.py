"""Local integration test. Every successful burst persists 9873 rows. Run from project root."""
from scale import TOTAL, GROUPS, PARTITIONS
import argparse
import datetime as dt
import json
import os
import pathlib
import subprocess
import time
import urllib.request
import urllib.error
import socket
import shutil
import uuid
import ssl

ROOT = "http://127.0.0.1:5410/api/"
client = urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=".run/ca.crt")))
def admin_headers():
    return {"X-Swap-Service":pathlib.Path(".run/automation.key").read_text().strip(),"X-Swap-Intent":"control"}
report = {"started": dt.datetime.now(dt.timezone.utc).isoformat(), "batches": []}


def get(path="overview", body=None):
    request = urllib.request.Request((ROOT if body is None else "https://127.0.0.1:5412/api/") + path,
        data=None if body is None else json.dumps(body).encode(),
        headers={"Content-Type": "application/json",**(admin_headers() if body is not None else {})})
    with client.open(request, timeout=8) as response:
        return json.load(response)


def control(action, speed=1):
    return get("simulation", {"action": action, "speed": speed})


# 统计接口按秒发布，等待条件成立再断言，避免把一次旧快照误判为失败。
def wait(predicate, label, seconds=90):
    deadline = time.monotonic() + seconds
    last = None
    while time.monotonic() < deadline:
        try:
            state = get()
            if predicate(state):
                print("PASS", label, flush=True)
                return state
            last = {k: state[k] for k in ("speed", "total", "offline", "pending", "pipe")}
        except (OSError, TypeError, KeyError) as err:
            last = str(err)
        time.sleep(.4)
    raise RuntimeError((label, last))


def restore_speed(speed):
    # 串联多轮测试时，先等下一帧确认原速度，避免后一轮读到前一轮的暂停快照。
    control("speed",speed)
    wait(lambda s:s["speed"]==speed and all(n["reachable"] for n in s["topology"]["fleets"]),
         "daily speed restored",30)


def compose(*args):
    env = os.environ.copy()
    env.pop("DOCKER_CONTEXT", None)
    if os.uname().sysname == "Darwin":
        env["DOCKER_HOST"] = "unix://" + str(pathlib.Path.home()/".colima/swappulse/docker.sock")
    mode = pathlib.Path(".run/monitor-mode")
    if "COMPOSE_FILE" not in env and (not mode.exists() or mode.read_text().strip()=="local"):
        env["COMPOSE_FILE"]="compose.yaml:compose.local.yaml"
    cli = ["docker-compose"] if shutil.which("docker-compose") else ["docker", "compose"]
    return subprocess.check_output([*cli, "-p", "swappulse-v14", *args], env=env, text=True)


# 直接统计站端容器中连接到 1883 端口的已建立 TCP 连接，独立核对面板在线数。
def verify_tcp():
    counts=[]
    peers={}
    for i in range(4):
        sockets = compose("exec","-T",f"fleet{i}","cat","/proc/net/tcp","/proc/net/tcp6").splitlines()
        # 多个代理允许相同本地端口连接不同远端。必须按 TCP 四元组去重。
        local = {(a[1],a[2]) for a in map(str.split, sockets) if len(a)>3 and a[2].endswith(":075B") and a[3]=="01"}
        counts.append(len(local))
        # Docker 桥接网络使用 IPv4，双栈 socket 在 tcp6 中记录为 IPv4-mapped 地址。
        for _,remote in local:
            host=socket.inet_ntoa(bytes.fromhex(remote.split(":")[0][-8:])[::-1])
            peers[host]=peers.get(host,0)+1
    report["tcpDestinations"]=peers
    report["tcpPerFleet"] = counts
    report["tcpConnections"] = sum(counts)
    print("Established MQTT TCP sockets", counts, flush=True)
    assert counts == GROUPS, counts


def stable(s, workers=4):
    return (s["fleet"]["connected"]==TOTAL and s["pipe"]["ready"] and
            s["pipe"]["workers"]==workers and s["pending"]==0 and s["pipe"]["queued"]==0
            and all(n["connected"] == GROUPS[n['index']] for n in s["topology"]["fleets"]))


def primary():
    # 从 Patroni 的实时状态中选择主库；故障期间没有可写节点就明确报错。
    pg=next(g for g in get("ha")["groups"] if g["name"]=="PostgreSQL")
    candidates=[n["name"] for n in pg["nodes"] if n["up"] and n["role"]=="主库"]
    if len(candidates)!=1 or candidates[0] not in ("pg1","pg2","pg3"):
        raise RuntimeError("没有唯一主库")
    return candidates[0]


def ledger(run):
    # 独立从 PG 核对每个站组、每个队列和每个实际写入进程的记录数。
    key = str(uuid.UUID(run))
    sql=f"""SELECT (station_id-1)/2500, station_id%2, worker, gateway, count(*)
      FROM swaps WHERE run_id='{key}' GROUP BY 1,2,3,4 ORDER BY 1,2,3,4"""
    rows=compose("exec","-T",primary(),"psql","-U","swaps","-At","-c",sql).strip().splitlines()
    groups=[0]*4
    partitions=[0]*2
    workers={}
    via=[0,0]
    for line in rows:
        group,part,worker,gate,n=line.split("|")
        via[int(gate)]+=int(n)
        groups[int(group)]+=int(n)
        partitions[int(part)]+=int(n)
        workers[worker]=workers.get(worker,0)+int(n)
    assert groups==GROUPS and partitions==PARTITIONS, rows
    return dict(groups=groups, partitions=partitions, gateways=via, byWorker=workers)


def burst(workers=4, clock_retries=0, single=None):
    before=wait(lambda s:stable(s,workers) and s["topology"]["canStart"],"all groups armed")
    # 宿主机单调钟独立计时，覆盖 HTTP、预备、统一发令等待和快照刷新，不作单笔延迟使用。
    start_host=time.perf_counter_ns()
    plan=control("burst")
    try:
        control("burst")
    except urllib.error.HTTPError as e:
        assert e.code==409,e
    else:
        raise AssertionError("overlapping burst unexpectedly accepted")
    # 只认本轮 ID，避免上一轮已完成的缓存快照导致假阳性。
    def completed(s):
        t=s["fleet"]["test"]
        # 站端收到原始回执后，仍可能有先前的超时重传尚未走完链路。
        # 快照中的网关计数和数据库读数取自不同进程，等收支相等后再做独立对账。
        incoming=s["pipe"]["published"]-before["pipe"]["published"]
        accounted=s["total"]-before["total"]+s["ignored"]-before["ignored"]
        return (t and t["run"]==plan["run"] and t["confirmed"]==TOTAL and
                t["published"]+t["failed"]==TOTAL and stable(s,workers)
                and s["total"] >= before["total"]+TOTAL and incoming==accounted)
    state=wait(completed,"9873 receipts and no backlog",100)
    observed_ms=round((time.perf_counter_ns()-start_host)/1000000,2)
    t=state["fleet"]["test"]
    data=get("batches/"+t["run"])
    accounting=ledger(t["run"])
    delta=state["total"]-before["total"]
    counts=[n["confirmed"] for n in state["topology"]["fleets"]]
    gateways=[n["published"]-p["published"] for n,p in zip(state["topology"]["gateways"],before["topology"]["gateways"])]
    kind=("only-"+("A" if single==0 else "B")) if single is not None else ("burst" if workers==4 else "worker-offline")
    sample={"type":kind,"client":t,"ledger":data,"sql":accounting,
            "gatewayDeltas":gateways,"stationReceipts":counts,"countDelta":delta,
            "duplicateDelta":state["ignored"]-before["ignored"],"parallelControlRejected":True}
    sample["hostObservedMs"]=observed_ms
    sample["timingVerified"] = data["lastWriteMs"] <= t["lastReceiptUtcMs"]+1 and t["clockDriftMs"] < 50
    report["batches"].append(sample)
    print(json.dumps(sample),flush=True)
    assert data["rows"]==data["stations"]==data["uniqueIds"]==TOTAL, data
    assert data["partitions"] == PARTITIONS and len(gateways)==2, sample
    assert data["gateways"]==accounting["gateways"] and sum(data["gateways"])==TOTAL
    assert all(n >= booked for n,booked in zip(gateways,data["gateways"]))
    if single is not None:
        assert gateways[1-single]==0 and data["gateways"][single]==TOTAL
    else:
        assert min(data["gateways"])>0, "两台网关必须均有实际入账"
    archive=next(row for row in get("history") if row["run"]==t["run"])
    assert archive["rows"]==TOTAL and archive["partitions"]==data["partitions"] and archive["gateways"]==data["gateways"]
    assert archive["metrics"]==t and archive["timingVerified"]==sample["timingVerified"],archive
    sample["archiveVerified"]=True
    assert sum(gateways)==TOTAL+sample["duplicateDelta"] and sample["duplicateDelta"]>=0, sample
    assert delta==TOTAL and counts==GROUPS
    assert t["started"]==plan["startMs"] and t["attempts"]==TOTAL and t["published"]==TOTAL and t["failed"]==0
    assert t["maxInflight"]>1 and t["maxInflight"]<=TOTAL and t["confirmed"]==TOTAL
    assert sum(r["count"] for r in state["regions"])==state["today"]
    assert len(accounting["byWorker"])==data["workers"]==workers
    # 先完成数据一致性断言，任何数据异常直接失败。计时异常的样本会完整保留，只有显式指定才追加计时复测。
    if not sample["timingVerified"]:
        print("CLOCK WARNING", t["run"], t["clockDriftMs"], data["lastWriteMs"], t["roundTripMs"], flush=True)
        if opts.functional:
            return state
        if clock_retries > 0:
            return burst(workers,clock_retries-1,single)
        raise AssertionError("时钟校验未通过，本轮不可用于性能结论")
    return state


def run(faults, outage, rounds, clock_retries):
    catalog=get("stations")
    assert [n["id"] for n in catalog]==list(range(1,TOTAL+1))
    assert len({(n["city"],n["name"]) for n in catalog})==TOTAL
    wait(lambda s:s["fleet"]["connected"]==TOTAL and s["pipe"]["workers"]==4
         and s["cache"] and s["pipe"]["ready"] and s["topology"]["readyGateways"]==2,"fleet and consumers ready",180)
    control("speed",0)
    wait(lambda s:s["speed"]==0 and stable(s),"idle queue")
    verify_tcp()
    for i in range(rounds):
        state=burst(4,clock_retries)
    control("duplicate")
    after=wait(lambda s:s["ignored"]>state["ignored"] and stable(s),"duplicate rejected")
    assert after["total"]==state["total"]
    report["duplicate"]={"ignoredDelta":after["ignored"]-state["ignored"],"countDelta":after["total"]-state["total"]}
    # 断网模拟应留下待发记录。恢复后以完整入账和队列清空为通过条件。
    if outage:
        before=wait(lambda s:s["topology"]["canStart"] and stable(s),"outage ready")
        control("outage1000")
        off=wait(lambda s:s["offline"]==1000 and s["pending"]==1000,"1000 clients disconnected")
        assert off["total"]==before["total"]
        state=wait(lambda s:stable(s) and s["replays"]>=before["replays"]+1000,"offline backlog flushed")
        assert state["total"]==before["total"]+1000
        report["outage"]={"offline":off["offline"],"pending":off["pending"],"replayed":state["replays"]-before["replays"],
                          "totalDelta":state["total"]-before["total"],"seconds":state["now"]-before["now"]}
    # 此分支只操作 V14 容器，通过 finally 恢复网关与消费者。
    if faults:
        # 分区 0 的一个副本停机，另一个须能独立处理该分区全部 4936 笔。只操作 V14 项目。
        try:
            compose("stop","-t","5","worker0a")
            burst(3,clock_retries)
        finally:
            compose("start","worker0a")
        wait(lambda s:stable(s),"four consumers restored")
        # 真停容器，不调用演练接口。先验证两个单网关方向，随后才验证全断保护。
        for missing in (1,0):
            target="ingress"+str(missing)
            try:
                compose("stop","-t","6",target)
                wait(lambda s:stable(s) and s["topology"]["readyGateways"]==1
                     and s["topology"]["gateways"][1-missing]["ready"],"single gateway ready")
                burst(4,clock_retries,1-missing)
            finally:
                compose("start",target)
            wait(lambda s:stable(s) and s["topology"]["readyGateways"]==2,"dual gateways restored")
        try:
            compose("stop","-t","6","ingress0","ingress1")
            wait(lambda s:not s["pipe"]["ready"] and not s["topology"]["canStart"],"missing gateway visible")
            try:
                control("burst")
            except urllib.error.HTTPError as e:
                assert e.code==409
                report["incompleteTopologyRejected"]=True
            else:
                raise AssertionError("missing gateway not detected")
        finally:
            compose("start","ingress0","ingress1")
        wait(lambda s:stable(s) and s["topology"]["readyGateways"]==2,"all gateway lanes restored")
        before_restart=get("history")
        compose("restart","-t","6","board1")
        wait(lambda s:stable(s) and s["topology"]["readyGateways"]==2,"coordinator restarted")
        assert before_restart==get("history")
        report["archiveSurvivedRestart"]=True
    assert get()["pipe"]["invalid"]==0


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--faults",action="store_true",help="Exercise V14 worker and ingress availability")
    parser.add_argument("--outage",action="store_true")
    parser.add_argument("--rounds",type=int,choices=range(1,11),default=1)
    parser.add_argument("--report",default="reports/check.json")
    parser.add_argument("--clock-retries",type=int,choices=range(0,4),default=0,
                        help="当批次仅计时异常时额外允许的全站复测次数，每次实际新增 9873 笔")
    parser.add_argument("--functional",action="store_true",
                        help="仅验收连接、并发与账务，记录全部时钟异常，不将异常样本作为性能验收依据")
    opts=parser.parse_args()
    if opts.functional and opts.clock_retries:
        parser.error("--functional 与 --clock-retries 不可同时使用")
    report["mode"]="functional" if opts.functional else "strict"
    original=wait(lambda s:s["fleet"]["connected"]==TOTAL and s["topology"]["readyGateways"]==2,
                  "all station groups ready",200)["speed"]
    try:
        run(opts.faults,opts.outage,opts.rounds,opts.clock_retries)
        report["functionalPassed"]=True
        report["timingUnverified"]=[b["client"]["run"] for b in report["batches"] if not b["timingVerified"]]
        report["passed"]=True
    finally:
        try:
            restore_speed(original)
        except Exception as e:
            report["restoreError"]=str(e)
            report["passed"]=False
            raise
        finally:
            path=pathlib.Path(opts.report)
            path.parent.mkdir(exist_ok=True)
            path.write_text(json.dumps(report,indent=2)+"\n")
