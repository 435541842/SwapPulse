"""停止生成模拟订单，在限时内等站端与消息队列清空。失败时不删除任何待发记录。"""
import argparse,os,sys,time,json
from pathlib import Path
root=Path(__file__).resolve().parent.parent
os.chdir(root)
sys.path.insert(0,str(root/"tests"))
import check
from monitor import now,save
def drain(seconds):
    deadline=time.monotonic()+seconds
    check.control("speed",0)
    prior=None
    while time.monotonic()<deadline:
        try:
            s=check.get()
            edge=check.get("edge")
            nodes=edge["nodes"]
            ready=(len(nodes)==4 and edge["groups"]==4 and s["speed"]==0 and
                all(n["speed"]==n["pending"]==n["active"]==0 and not n["reserved"] for n in nodes)
                and s["pending"]==s["pipe"]["queued"]==0 and s["pipe"]["ready"])
            mark=(edge["generated"],edge["confirmed"],s["total"],s["ignored"],s["pipe"]["published"])
            if ready and prior==mark:
                result=dict(at=now(),online=edge["connected"],groups=edge["groups"],pending=edge["pending"],
                    generated=edge["generated"],confirmed=edge["confirmed"],queued=s["pipe"]["queued"],ledger=s["total"],
                    speed=s["speed"],passed=True)
                print("已暂停生成，待发及排队均为零",result)
                return result
            prior=mark if ready else None
        except (OSError,KeyError,ValueError,TypeError):
            prior=None
        time.sleep(2)
    raise RuntimeError("排空超时")
if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--seconds",type=int,default=45)
    p.add_argument("--report",action="store_true")
    args=p.parse_args()
    try:
        result=drain(args.seconds)
        if args.report:save("drain",result)
    except (OSError,RuntimeError) as e:
        print("未能确认排空，将保留待发卷供下次恢复",type(e).__name__,file=sys.stderr)
        sys.exit(1)
