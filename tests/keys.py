"""独立自动化密钥轮换和三个站点入口的真实 TLS 对照试验。仅在站组启动前跑。"""
from check import compose,admin_headers
from security import transport,call
from monitor import now,save
import subprocess,time,shutil
def run():
    cli=["docker-compose"] if shutil.which("docker-compose") else ["docker","compose"]
    cli+=["-p","swappulse-v14"]
    def valid(header):return call(transport(),"ops/status",custom=header)[0]
    if not __debug__ or any(n.startswith("fleet") for n in compose("ps","--status","running","--services").split()):
        raise RuntimeError("仅限启用断言且四个站组都未运行时轮换测试凭据")
    old=admin_headers()
    assert valid(old)==200
    subprocess.run(["python3","ops/rotate.py","--rotate"],check=True)
    assert valid(old)==401 and valid(admin_headers())==200
    print("PASS service credential rotation",flush=True)
    previous=compose("run","--rm","--no-deps","-T","--entrypoint","cat","fleet0","/pki/1.pem")
    assert "PRIVATE KEY" in previous
    compose("run","--rm","--no-deps","-T","pki","pki","1")
    begin=time.monotonic()
    for _ in range(10):
        result=subprocess.run(cli+["run","--rm","--no-deps","-T","fleet0","check-revocation"],input=previous,
            text=True,capture_output=True,timeout=75)
        if result.returncode==0 and result.stdout.count('denied=True')==3:break
        print("Awaiting broker CRL refresh",result.returncode,flush=True)
        time.sleep(12)
    else:raise RuntimeError("not all brokers rejected the old certificate")
    print(result.stdout.strip())
    save("key-rotation",dict(at=now(),serviceOld=401,serviceNew=200,previousCertDeniedSites=3,newCertAcceptedSites=3,
        elapsedIncludingPollSeconds=round(time.monotonic()-begin,2),passed=True))
if __name__=="__main__":run()
