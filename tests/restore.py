"""用两个独立标记实测 PostgreSQL 按时间还原，恢复容器不接入网络。"""
import datetime,json,subprocess,time,uuid
from pathlib import Path
from check import compose,primary
def sh(*a,data=None):return subprocess.check_output(["bash","ops/backup.sh",*a],text=True,input=data,timeout=180).strip()
def sql(q):
    return compose("exec","-T",node,"psql","-X","-U","postgres","-d","swaps","-v","ON_ERROR_STOP=1","-At","-c",q).strip()
node=primary()
sh("now")
base=sh("latest")
id=uuid.uuid4().hex
sql("CREATE TABLE IF NOT EXISTS restore_probe(id text primary key); INSERT INTO restore_probe VALUES ('"+id+"-before')")
target=sql("SET TIME ZONE 'UTC';SELECT clock_timestamp()").splitlines()[-1]
time.sleep(.6)
sql("INSERT INTO restore_probe VALUES ('"+id+"-after')")
file=sql("SELECT pg_walfile_name(pg_switch_wal())")
for i in range(60):
    if compose("exec","-T","backup","sh","-c",f'test -s /wal/{file}.gz && echo ok || echo no').strip()=="ok":break
    time.sleep(1)
else:raise RuntimeError("WAL archive timeout")
q="SELECT id FROM restore_probe WHERE id LIKE '"+id+"%' ORDER BY id;"
data=sh("recover",base,target,data=q)
assert id+"-before" in data and id+"-after" not in data,data[:260]
assert len(sql(q).splitlines())==2
Path('reports/pitr.json').write_text(json.dumps(dict(base=base,targetUtc=target,archived=file,live=2,restored=1,network="none",passed=True),indent=2))
print("PASS PITR",base,target)
