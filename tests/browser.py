"""由测试工具创建一次性账号。仅向本地临时浏览器传入这一次登录的凭据。"""
import json,subprocess,sys
from users import create,otp
target=sys.argv[1] if len(sys.argv)>1 else "ops"
if target not in ("ops","ui"):raise ValueError("ops or ui")
name,password,seed=create("admin" if target=="ops" else "operator")
subprocess.run(["node","tests/"+target+".cjs",*sys.argv[2:]],input=json.dumps([name,password,otp(seed)]),text=True,check=True,timeout=360)
