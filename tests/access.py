"""停止一条外部访问路径，用另一条入口核验三台协调器。站端消息不经过 HTTP 负载均衡。"""
from scale import TOTAL
import time, json
from pathlib import Path
from sites import request
from ha import ready
from check import compose, get, control, wait, restore_speed, stable

def collect(port):
    boards=set()
    until=time.monotonic()+40
    while time.monotonic()<until:
        try:
            status,via,data=request(port,"overview")
            if status==200 and data["board"]==via and data["fleet"]["connected"]==TOTAL:
                boards.add(via)
                if boards=={"board1","board2","board3"}:return sorted(boards)
        except OSError:
            pass
        time.sleep(.2)
    raise RuntimeError((port,boards))

def check_paths():
    ready()
    output=[]
    for service,port in (("access1",5411),("access2",5410)):
        try:
            compose("stop","-t","1",service)
            assert not compose("ps","--status","running","-q",service).strip()
            boards=collect(port)
            code,via,_=request(port,"simulation",{"action":"speed","speed":5})
            assert code==200
            a=request(port,"edge")[2]
            time.sleep(4)
            b=request(port,"edge")[2]
            assert a["groups"]==b["groups"]==4 and b["generated"]>a["generated"] and b["confirmed"]>a["confirmed"]
            output.append(dict(offline=service,port=port,responding=boards,controlledBy=via,
                          newEvents=b["generated"]-a["generated"],receipts=b["confirmed"]-a["confirmed"]))
            print("PASS",output[-1],flush=True)
        finally:
            compose("start",service)
            collect(5410 if port==5411 else 5411)
    Path("reports/access.json").write_text(json.dumps(output,indent=2)+"\n")

if __name__=="__main__":
    speed=get()["speed"]
    try:check_paths()
    finally:restore_speed(speed)
