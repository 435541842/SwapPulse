"""只读验证站点已自动回到首选机房，无需重启模拟器。"""
import datetime, json
from pathlib import Path
from check import verify_tcp, get
from ha import ready
from sites import routes_up, tcp_routes

if __name__=="__main__":
    ready()
    initial=get("edge")["routes"]
    snapshot=routes_up()
    verify_tcp()
    actual=tcp_routes()
    if actual!=[3291,3291,3291]:
        raise RuntimeError(("站点尚未回到首选机房",actual))
    result=dict(at=datetime.datetime.now(datetime.timezone.utc).isoformat(),before=initial,
        telemetry=snapshot["routes"],tcp=actual,standby=snapshot["standby"],passed=True)
    Path("reports").mkdir(exist_ok=True)
    Path("reports/rebalance.json").write_text(json.dumps(result,indent=2)+"\n")
    print("PASS preferred sites",actual)
