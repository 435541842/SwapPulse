"""根据同一套配置生成本机 6 GB 的轻量采集配置，不向已停止的副本尝试双写。"""
from pathlib import Path
p=Path("monitor/collector")
s=(p/'config.yaml').read_text()
s=s[:s.index("  otlphttp/tempo2:")]+s[s.index("service:"):]
s=s.replace(", otlphttp/tempo2","").replace(", otlphttp/loki2","")
(p/'local.yaml').write_text(s)
p=Path('monitor/prometheus')
s=(p/'config.yaml').read_text()
for key in ['grafana2:3000','tempo2:3200','loki2:3100','otel2:8888']:
    s=s.replace(", '"+key+"'","")
(p/'local.yaml').write_text(s)
