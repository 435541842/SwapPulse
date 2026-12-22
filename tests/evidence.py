"""在压测后按四个站组抽查已存的追踪 ID，并检查每个服务是否可见。"""
from scale import TOTAL
import json,uuid,base64
from pathlib import Path
from monitor import prom,until,save,now
from check import primary,compose,get
def collect():
    run=uuid.UUID(json.loads(Path('reports/baseline.json').read_text())['batches'][0]['client']['run'])
    sql=f"""SELECT count(*),count(distinct split_part(traceparent,'-',2)) FROM swaps WHERE run_id='{run}';
    SELECT id,station_id,split_part(traceparent,'-',2) FROM swaps WHERE run_id='{run}' AND station_id in (1,2502,5003,7504) ORDER BY station_id;"""
    raw=compose("exec","-T",primary(),"psql","-X","-U","swaps","-At","-c",sql).strip().splitlines()
    print("batch rows | distinct trace ids",raw[0],flush=True)
    assert raw[0]==f"{TOTAL}|{TOTAL}" and len(raw)==5
    report=dict(at=now(),batch=str(run),distinctTraceIds=TOTAL,samples=[])
    for line in raw[1:]:
        key,station,trace=line.split("|")
        def sample():
            d=get("track/"+key)
            spans=[s for b in (d.get("tempo") or {}).get("batches",[]) for ss in b["scopeSpans"] for s in ss["spans"]]
            names={s["name"] for s in spans}
            logs=[v[1] for l in (d.get("loki") or {}).get("data",{}).get("result",[]) for v in l["values"]]
            assert d["traceId"]==trace
            if not {"station.created","mqtt.publish","ingress.receive","rabbitmq.publish","rabbitmq.consume","postgres.commit","worker.ack","station.receipt"}<=names:return
            assert {base64.b64decode(s["traceId"]).hex() for s in spans}=={trace}
            if not all(any(stage in l and key in l and trace in l for l in logs) for stage in ("postgres.commit","station.receipt")):return
            return dict(id=key,station=int(station),traceId=trace,stages=sorted(names),logs=len(logs))
        report["samples"].append(until(sample,"station "+station,30))
    report["transport"]={}
    for name in ["otelcol_exporter_send_failed_spans_total","otelcol_exporter_send_failed_log_records_total","tempo_distributor_spans_received_total","loki_distributor_lines_received_total","otelcol_receiver_accepted_spans_total","otelcol_receiver_accepted_log_records_total"]:
        result=prom("sum("+name+")")
        report["transport"][name]=float(result[0]["value"][1]) if result else None
    print(report["transport"])
    report["passed"]=True
    save("batch-traces",report)
if __name__=="__main__":collect()
