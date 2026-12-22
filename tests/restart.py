"""停启整套 V14，验证保留全部已完成的历史批次。仅在测试环境使用。"""
from pathlib import Path
import json,subprocess,time
import check as api
from ha import ready

def verify():
    root=Path(".run")
    root.mkdir(exist_ok=True)
    saved=root/"before-restart.json"
    if not saved.exists():
        ready()
        start=api.wait(lambda s:api.stable(s) and s["topology"]["canStart"],"all groups settled")
        saved.write_text(json.dumps(dict(history=api.get("history"),total=start["total"])))
        subprocess.run(["bash","ops/manage.sh","stop"],check=True)
    before=json.loads(saved.read_text())
    subprocess.run(["bash","ops/manage.sh","build"],check=True)
    ready()
    now=api.wait(lambda s:api.stable(s) and s["topology"]["readyGateways"]==2 and s["cache"],
                   "all stations and middleware back",220)
    api.verify_tcp()
    assert now["total"]>=before["total"]
    history=api.get("history")
    assert history==before["history"] and len(history)>0
    Path("reports").mkdir(exist_ok=True)
    Path("reports/restart.json").write_text(json.dumps(dict(passed=True,previousTotal=before["total"],
        afterTotal=now["total"],matchedRuns=[r["run"] for r in history],tcp=api.report["tcpPerFleet"]),indent=2)+"\n")
    saved.rename(root/"restart-verified.json")
    print("PASS saved archive",len(history))
if __name__=="__main__":verify()
