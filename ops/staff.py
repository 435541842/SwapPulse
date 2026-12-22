"""在 V14 本机身份服务创建、重置、停用演示员工。秘密从标准输入传入，不进入命令行。"""
import argparse,base64,getpass,json,os,re,shutil,secrets,subprocess,sys
from pathlib import Path
def apply(name,role,password="",key=""):
    if not re.fullmatch("[a-z][a-z0-9_-]{2,39}",name):raise ValueError("账号需小写字母开头，长度 3 到 40")
    if role not in ("viewer","operator","admin","disabled"):raise ValueError("未知角色")
    env=os.environ.copy()
    if sys.platform=="darwin":env["DOCKER_HOST"]="unix://"+str(Path.home()/".colima/swappulse/docker.sock")
    env.pop("DOCKER_CONTEXT",None)
    cmd=["docker-compose"] if shutil.which("docker-compose") else ["docker","compose"]
    subprocess.run(cmd+["-p","swappulse-v14","exec","-T","idp","dotnet","SwapPulseV14.dll","account"],env=env,
        input=json.dumps(dict(Name=name,Role=role,Password=password,Key=key))+"\n",text=True,check=True,stdout=subprocess.DEVNULL)
def newkey():return base64.b32encode(secrets.token_bytes(20)).decode()
if __name__=="__main__":
    os.chdir(Path(__file__).resolve().parent.parent)
    p=argparse.ArgumentParser()
    p.add_argument("name")
    p.add_argument("role",choices=["viewer","operator","admin","disabled"])
    args=p.parse_args()
    if args.role=="disabled":
        apply(args.name,"disabled")
        print("已停用并撤销现有账号会话");sys.exit()
    if not sys.stdin.isatty() or not sys.stdout.isatty():p.error("请在交互终端办理")
    print("同名账号会重置密码和验证器，使原会话失效。")
    pw=getpass.getpass("设置个人密码（至少 14 位） ")
    if len(pw)<14 or pw!=getpass.getpass("重复输入密码 "):p.error("密码过短或输入不一致")
    seed=newkey()
    apply(args.name,args.role,pw,seed)
    print("请在验证器手动添加时间型 TOTP 账号。每 30 秒更新 6 位数字，使用 SHA1。")
    print("一次性显示设置密钥",seed)
