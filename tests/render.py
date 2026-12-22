"""将三份已经过验收的报告制成离线回放。只嵌入显示需要的数值和实例编号。"""
from pathlib import Path
import json

def read(i):
    raw=json.loads(Path(f"reports/site-{i}.json").read_text())
    if not raw.get("passed") or raw["site"]!=i or not raw.get("tcpRestoredBySite"):
        raise ValueError(f"机房 {i} 未完成回切验证")
    points=[dict(raw["atCut"],seconds=0),*raw["samples"],raw["steadyStart"],raw["steadyEnd"],raw["after"],raw["end"]]
    keys=("seconds","connected","routes","pending","backupSent","confirmed","generated")
    frames=[{k:p[k] for k in keys} for p in points]
    return dict(site=i,frames=frames,offline=raw["offlineAt"],start=raw["started"],
                postgres=[raw["primaryBefore"],raw["primaryDuring"]],browser=raw.get("browser"),
                first=raw["inFlight"]["ledger"]["uniqueIds"],fresh=raw["fresh"]["ledger"]["uniqueIds"],
                routes=raw["tcpDuringBySite"],returned=raw["tcpRestoredBySite"],daily=raw["daily"],
                added=raw["ledgerAfter"]-raw["ledgerBefore"],confirm=raw["end"]["confirmed"]-raw["before"]["confirmed"],
                duplicate=raw["duplicateDelta"],duration=raw["downSeconds"])

if __name__=="__main__":
    data=json.dumps([read(i) for i in (1,2,3)],ensure_ascii=False,separators=(",",":")).replace("<","\\u003c")
    view=Path("tests/replay.html").read_text().replace("/*INSERT*/[]",data)
    Path("reports/机房演练回放.html").write_text(view)
