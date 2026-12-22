"""V12 真正通过设备证书、MQTT、队列和数据库验证订单。"""
import json,uuid,time,subprocess,shutil
from check import primary
from audit import sql
from monitor import save,now
from security import call,login

def probe(rows,station=1):
    cli=["docker-compose"] if shutil.which("docker-compose") else ["docker","compose"]
    run=subprocess.run(cli+["-p","swappulse-v14","run","--rm","--no-deps","-T",f"fleet{(station-1)//2500}","station-probe",str(station)],
        input="".join(json.dumps(r)+"\n" for r in rows),text=True,check=True,capture_output=True,timeout=110)
    return [json.loads(l)["ack"] for l in run.stdout.splitlines() if l.startswith('{"id"')]

def run():
    node=primary()
    prefix="TEST-"+uuid.uuid4().hex
    ts=int(time.time())-5
    def event(i,status,delta=0):
        return dict(id=str(uuid.uuid4()),stationId=1,seconds=120,orderId=prefix+str(i),batteryId="BAT-A",at=ts+delta,outcome=status)
    good=event(1,"completed",3)
    rows=[event(1,"started"), event(1,"interrupted",1),event(1,"started",2),good,good,
          dict(good,id=str(uuid.uuid4())),event(2,"failed"),event(3,"cancelled"),event(2,"completed",4),
          dict(good,orderId=prefix+"4"),dict(good,id=str(uuid.uuid4()),batteryId="BAT-B")]
    acks=probe(rows)
    assert acks==[True]*8+[False]*3,acks
    a=login()
    assert call(a,"ops/orders?station=1&order="+prefix+"1")[1][0]["status"]=="completed"
    assert sql(node,f"SELECT count(*) FROM swaps WHERE id IN (SELECT id FROM order_events WHERE code LIKE '{prefix}%')")=="1"
    assert sql(node,f"SELECT count(*) FROM order_conflicts WHERE code LIKE '{prefix}%'")=="3"
    assert sql(node,f"SELECT count(*) FROM swap_orders WHERE code LIKE '{prefix}%'")=="3"
    dev="ops/devices/2"
    assert call(login("operator"),dev+"/disable",{})[0]==403
    assert call(a,dev+"/retire",{})[0]==409
    for action,state in zip(["disable","retire","register","activate"],["disabled","retired","pending","active"]):
        code,data=call(a,dev+"/"+action,{"serial":"NEW-"+prefix})
        assert code==200 and data["state"]==state,(code,data)
        assert call(a,dev,port=5413)[1]["state"]==state
        if state=="disabled":assert probe([dict(event(5,"completed"),stationId=2)],2)==[False]
    assert call(a,"ops/check",{})[0]==200
    assert not call(a,"ops/status")[1]["mismatch"]
    save("v12",dict(at=now(),order=prefix+"1",completed=1,failed=1,cancelled=1,duplicateRetries=2,conflicts=3,
        acks=acks,device=["active","disabled","retired","pending","active"],disabledBlocked=True,passed=True))
    print("PASS V12 MQTT orders, retries, conflicts, device lifecycle")
if __name__=="__main__":run()
