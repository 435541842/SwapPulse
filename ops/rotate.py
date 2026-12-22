"""无明文命令行参数。服务仅保存摘要，先允许双密钥再原子替换客户端文件。"""
from pathlib import Path
import os,secrets,hashlib,subprocess,sys,shutil,fcntl
os.umask(0o077)
root=Path(".run")
root.mkdir(exist_ok=True)
key=root/"automation.key"
cli=["docker-compose"] if shutil.which("docker-compose") else ["docker","compose"]
def publish(tokens):
    data="".join(hashlib.sha256(t.encode()).hexdigest()+"\n" for t in tokens)
    subprocess.run(cli+["-p","swappulse-v14","run","--rm","-T","--no-deps","key-init"],input=data,text=True,check=True)
with (root/"key.lock").open("w") as handle:
    fcntl.flock(handle,fcntl.LOCK_EX)
    old=key.read_text().strip() if key.exists() else ""
    if old and "--rotate" not in sys.argv:
        publish([old])
    else:
        new=secrets.token_hex(32)
        if old:publish([old,new])
        tmp=key.with_suffix(".next")
        tmp.write_text(new+"\n")
        os.replace(tmp,key)
        publish([new])
print("V14 service key installed")
