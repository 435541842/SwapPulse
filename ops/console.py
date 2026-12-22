"""本机 CLI 通过项目 CA 验证服务身份，以自动化身份调用运维接口，不输出凭据。"""
import argparse,json,sys,os
from pathlib import Path
base=Path(__file__).resolve().parent.parent
os.chdir(base)
sys.path.insert(0,str(base/"tests"))
from security import transport,call
from check import admin_headers
p=argparse.ArgumentParser()
p.add_argument("action",choices=["status","audit","delivery","check","dead","device","orders","conflicts","partitions"])
p.add_argument("station",type=int,nargs="?")
args=p.parse_args()
if (args.action=="device" or args.station is not None) and not 1<=(args.station or 0)<=9873:p.error("请输入 1～9873 的站号")
if not __debug__:p.error("请保留断言")
client=transport()
if args.action=="check":
    status,_=call(client,"ops/check",{},custom=admin_headers())
    if status!=200:raise RuntimeError("对账失败 "+str(status))
route={"orders":"orders"+(f"?station={args.station}" if args.station else ""),"device":f"devices/{args.station}","check":"status"}.get(args.action,args.action)
status,data=call(client,"ops/"+route,custom=admin_headers())
if status!=200:raise RuntimeError("查询失败 "+str(status))
print(json.dumps(data,indent=2,ensure_ascii=False))
