"""在本地收件器离线时触发 B 网关演练。始终恢复两个服务。"""
import check,time
from security import login,call
from monitor import now,save,until,get

def run():
    client=login()
    def inbox():
        status,data=call(client,'ops/delivery')
        return data if status==200 else None
    info=inbox()
    if not info or info["external"]:raise RuntimeError("仅可在本地接收模式演练")
    previous={a["id"] for a in info["recent"]}
    prior={a["at"] for a in check.get("alerts")}
    def find(phase):
        return next((a for a in check.get("alerts") if a["at"] not in prior and a["labels"].get("dc")=="B"
            and a["labels"]["alertname"]=="SwapGatewayDown" and a["status"]==phase),None)
    def received(status):
        data=inbox()
        if not data:return
        return next((a for a in data["recent"] if a["id"] not in previous and a["name"]=="SwapGatewayDown" and a["phase"]==status),None)
    r=dict(at=now(),external=False)
    until(lambda:check.get()["topology"]["readyGateways"]==2,"ready")
    stopped=False
    try:
        stopped=True
        check.compose("stop","-t","6","receiver")
        assert call(client,"ops/delivery")[0]==503
        check.control("pauseGate")
        r["active"]=until(lambda:next((a for a in get(9412,"/api/v2/alerts") if a["labels"]["alertname"]=="SwapGatewayDown" and a["labels"]["dc"]=="B"),None),"active in Alertmanager",42)
        r["firing"]=until(lambda:find("firing"),"observer received firing while receiver offline",30)
        time.sleep(6)
        assert inbox() is None
        logs=check.compose("logs","--since","60s","alertmanager","alertmanager2")
        r["retryLogged"]=any("webhook[1]" in l and "SwapGatewayDown" in l and "will retry" in l for l in logs.splitlines())
        assert r["retryLogged"],"需要找到接收器投递失败后的重试证据"
        check.compose("start","receiver")
        stopped=False
        r["retry"]=until(lambda:received("firing"),"independent receiver recovered and received firing",38)
    finally:
        try:check.control("resumeGate")
        finally:
            if stopped:check.compose("start","receiver")
    r["resolved"]=until(lambda:find("resolved"),"observer recovery")
    r["delivered"]=until(lambda:received("resolved"),"independent resolved")
    assert r["retry"]["id"].split('/')[0]==r["delivered"]["id"].split('/')[0]==r["firing"]["fingerprint"]
    assert r["delivered"]["state"]==r["retry"]["state"]=="local" and inbox()["sent"]==0
    until(lambda:check.get()["topology"]["readyGateways"]==2,"gateway restored")
    r["passed"]=True
    save("alerts",r)
    print("Retry logged:",r["retryLogged"])
if __name__=="__main__":run()
