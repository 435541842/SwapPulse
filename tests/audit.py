"""暂停日常模拟，核对三份账本、聚合、历史回执、队列及 TCP，会恢复原速。"""
import datetime, json, time
from pathlib import Path
import check as api
from ha import ready, queues, etcd_leader, rc_owner

ROOT=Path("reports")
def sql(node,query):
    return api.compose("exec","-T",node,"psql","-X","-U","swaps","-d","swaps","-v","ON_ERROR_STOP=1","-At","-c",query).strip()

def fingerprint(node):
    # 演示账本规模较小，按流水号排序再汇总所有列的内容摘要，避免只对行数。
    raw=sql(node,"""SELECT json_build_object('rows',count(*),'unique',count(distinct id),
          'minuteTotal',(SELECT sum(n) FROM minutes),'stationTotal',(SELECT sum(n) FROM station_day),
          'accepted',(SELECT sum(accepted) FROM counters),'duplicates',(SELECT sum(duplicates) FROM counters),
          'sha256',encode(sha256(convert_to(string_agg(row_to_json(s)::text, E'\\n' ORDER BY id),'UTF8')),'hex'))
          FROM swaps s""")
    return json.loads(raw)

def audit():
    ROOT.mkdir(exist_ok=True)
    ready()
    state=api.wait(lambda s:api.stable(s) and s["cache"] and s["speed"]==0 and
                   s["topology"]["readyGateways"]==2 and not any(n["reserved"] for n in s["topology"]["fleets"]),
                   "stations settled",180)
    api.verify_tcp()
    node=api.primary()
    deadline=time.monotonic()+75
    while True:
        copies={pg:fingerprint(pg) for pg in ("pg1","pg2","pg3")}
        if all(v==copies[node] for v in copies.values()): break
        if time.monotonic()>deadline: raise RuntimeError(copies)
        time.sleep(2)
    counts=copies[node]
    assert all(counts[k]==state["total"] for k in ("rows","unique","minuteTotal","stationTotal","accepted")),counts
    assert counts["duplicates"]==state["ignored"]
    print("PASS three matching PostgreSQL copies",counts)
    output=api.compose("exec","-T",node,"psql","-X","-U","swaps","-v","ON_ERROR_STOP=1","-P","pager=off","-c",Path("tests/reconcile.sql").read_text())
    (ROOT/"ledger.txt").write_text(output)
    invalid=sql(node,"""SELECT count(*) FROM (
        SELECT l.id FROM launches l LEFT JOIN swaps s ON s.run_id=l.id WHERE l.start_ms>0
        GROUP BY l.id HAVING count(s.id)<>l.expected OR count(DISTINCT s.station_id)<>l.expected
        OR coalesce((l.metrics->>'confirmed')::int,0)<>l.expected OR count(*) FILTER (WHERE s.station_id%2=0)<>l.expected/2
        OR min(s.station_id)<>1 OR max(s.station_id)<>l.expected
        UNION ALL SELECT run_id FROM swaps WHERE run_id IS NOT NULL GROUP BY run_id,worker
        HAVING count(DISTINCT station_id%2)>1) bad""")
    assert invalid=="0",invalid
    history=api.get("history")
    (ROOT/"history.json").write_text(json.dumps(history,indent=2,ensure_ascii=False)+"\n")
    topology=queues("mq1")
    assert all(len(q["online"])==3 for q in topology)
    raw=api.compose("exec","-T","mq1","rabbitmqctl","-q","list_queues","name","type","consumers",
                    "messages_ready","messages_unacknowledged","leader","online")
    (ROOT/"broker.txt").write_text(raw)
    lines=[line.split() for line in raw.splitlines() if line.startswith("swap.completed.v14.")]
    assert len(lines)==2 and all(r[1:5]==["quorum","2","0","0"] for r in lines),lines
    cache=api.compose("exec","-T","rc1","redis-cli","--raw","cluster","info").splitlines()
    slots=dict(x.split(":",1) for x in cache if x.startswith("cluster_slots_"))
    assert int(slots["cluster_slots_ok"])==16384
    views={}
    for i in range(1,7):
        lines=api.compose("exec","-T",f"rc{i}","redis-cli","-p",str(6379 if i<=3 else 6380),"--raw","cluster","nodes").splitlines()
        assert len(lines)==6 and all("noaddr" not in row and "fail" not in row and row.split()[7]=="connected" for row in lines)
        views[f"rc{i}"]=sorted(x.split()[1] for x in lines)
    assert all(v==views["rc1"] for v in views.values())
    snapshot=dict(redisViews=views,at=datetime.datetime.now(datetime.timezone.utc).isoformat(),primary=node,postgres=copies,
            ha=ready(),queues=topology,etcdLeader=etcd_leader("etcd1"),redisOwnerSlot=rc_owner("rc1"),slots=slots,
            tcp=api.report["tcpPerFleet"],pipe=state["pipe"],invalidBatches=int(invalid),passed=True)
    (ROOT/"audit.json").write_text(json.dumps(snapshot,ensure_ascii=False,indent=2)+"\n")
    print("PASS receipts, history, queues and replicas")
if __name__=="__main__":
    speed=api.get()["speed"]
    try:
        api.control("speed",0)
        audit()
    finally:
        api.restore_speed(speed)
