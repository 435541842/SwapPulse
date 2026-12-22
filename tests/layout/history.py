"""用新建的隔离 PostgreSQL 验证旧批次迁移、历史分母、重复启动及奇偶分区。"""
from pathlib import Path
import subprocess
schema=Path(".run/layout-9873.sql").read_text()
history=Path("Core/History.cs").read_text().split('db.CreateCommand("""',1)[1].split('"""',1)[0]
audit=Path("tests/audit.py").read_text().split('invalid=sql(node,"""',1)[1].split('"""',1)[0]
sql="""
CREATE TABLE launches(id uuid PRIMARY KEY, expires timestamptz NOT NULL, start_ms bigint, start_mono_us bigint, metrics jsonb);
INSERT INTO launches(id,expires,start_ms,metrics) VALUES (gen_random_uuid(),now(),1,'{"confirmed":10000}');
""" + schema + """
INSERT INTO launches(id,expected,expires,start_ms,metrics) VALUES (gen_random_uuid(),9873,now(),2,'{"confirmed":9873}');
INSERT INTO swaps(id,station_id,occurred,seconds,replayed,run_id,worker,gateway)
SELECT gen_random_uuid(),s,1700000000,130,false,l.id,'worker'||(s%2),s%2 FROM launches l CROSS JOIN LATERAL generate_series(1,l.expected) s;
""" + schema + """
SELECT count(*) FROM stations_enrolled;
SELECT expected,n,even FROM (""" + history + """) entries ORDER BY expected;
""" + audit + ";"
# 在空分区表上给测试明细指定一个临时分区。
sql=sql.replace("INSERT INTO swaps(","CREATE TABLE test_partition PARTITION OF swaps DEFAULT; INSERT INTO swaps(")
cmd=["docker","run","--rm","-i","--pull","never","--network","none","--user","postgres","--tmpfs","/tmp:size=128m",
     "--entrypoint","sh","postgres:17-alpine","-ec", """
    initdb -D /tmp/test -A trust >/dev/null
    pg_ctl -D /tmp/test -o "-k /tmp -h ''" -l /tmp/server.log -w start >/dev/null
    psql -h /tmp -X -v ON_ERROR_STOP=1 -Atq -d postgres
    pg_ctl -D /tmp/test -m fast -w stop >/dev/null
"""]
out=subprocess.check_output(cmd,input=sql,text=True).strip().splitlines()
assert out==["9873","9873|9873|4936","10000|10000|5000","0"],out
print("PASS fresh enrollment, legacy and new batches, audit",out)
