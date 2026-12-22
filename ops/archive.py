"""导出单月冷分区的事务快照。导出不删除在线数据，迟到补传后可再次运行。"""
import argparse,os,sys,re,subprocess,shutil,datetime,hashlib
from pathlib import Path
os.umask(0o077)
os.chdir(Path(__file__).resolve().parent.parent)
sys.path.insert(0,'tests')
from check import primary
p=argparse.ArgumentParser()
p.add_argument("month")
a=p.parse_args()
if not re.fullmatch(r"[1-9][0-9]{3}(0[1-9]|1[0-2])",a.month):p.error("month eg 202201")
root=Path(os.environ.get("SWAP_COLD_DIR",".run/cold"))
root.mkdir(exist_ok=True,parents=True)
dest=root/("cold-"+a.month+"-"+datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%S%f")+".csv")
temp=dest.with_suffix(".part")
cli=["docker-compose"] if shutil.which("docker-compose") else ["docker","compose"]
with temp.open("xb") as f:
    subprocess.run(cli+["-p","swappulse-v14","exec","-T",primary(),"psql","-Xq","-v","ON_ERROR_STOP=1","-U","swaps","-d","swaps","-c",
        f"COPY (SELECT * FROM cold.swaps_{a.month} ORDER BY occurred,id) TO STDOUT CSV HEADER"],stdout=f,check=True)
temp.replace(dest)
h=hashlib.sha256()
with dest.open("rb") as f:
    for chunk in iter(lambda:f.read(1048576),b""):h.update(chunk)
dest.with_suffix(".sha256").write_text(h.hexdigest()+"  "+dest.name+"\n")
print(dest.name,dest.stat().st_size,"bytes")
