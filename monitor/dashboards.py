"""生成可随镜像安装的 Grafana 中文仪表盘。仅标准库，在项目根目录执行。"""
from pathlib import Path
import json
root=Path("monitor/grafana/boards")
root.mkdir(parents=True,exist_ok=True)
prom=dict(type="prometheus",uid="prom")
loki=dict(type="loki",uid="loki")
tempo=dict(type="tempo",uid="tempo")
def board(uid,title):
    return dict(uid=uid,title=title,schemaVersion=40,version=1,timezone="Asia/Shanghai",editable=False,
        tags=["SwapPulse","V14"],refresh="10s",time={"from":"now-15m","to":"now"},panels=[],links=[
        dict(type="link",title="全国换电大屏",url="http://127.0.0.1:5410/",targetBlank=True),
        dict(type="link",title="流水追踪",url="http://127.0.0.1:5410/monitor.html",targetBlank=True),
        dict(type="link",title="告警中心",url="http://127.0.0.1:9412/",targetBlank=True)])
def panel(b,title,x,y,w,h,kind,ds=prom):
    p=dict(id=len(b["panels"])+1,title=title,type=kind,datasource=ds,gridPos=dict(x=x,y=y,w=w,h=h),targets=[],options={},fieldConfig={"defaults":{},"overrides":[]})
    b['panels'].append(p)
    return p
def stat(title,expr,x,bad=False):
    p=panel(b,title,x,0,4,4,"stat")
    p["targets"]=[dict(refId="A",expr=expr,instant=True,range=False,datasource=prom)]
    p['options']=dict(colorMode="value",graphMode="none",textMode="value",reduceOptions=dict(calcs=["lastNotNull"],values=False))
    p['fieldConfig']['defaults']=dict(unit="locale",decimals=0,color=dict(mode="thresholds"),thresholds=dict(mode="absolute",steps=[dict(value=None,color="green")]+([dict(value=1,color="orange")] if bad else [])))
def times(title,items,x,y,unit="short",w=12):
    p=panel(b,title,x,y,w,8,"timeseries")
    p["targets"]=[dict(refId=chr(65+i),expr=e,legendFormat=label,datasource=prom,range=True) for i,(e,label) in enumerate(items)]
    p["fieldConfig"]["defaults"]=dict(unit=unit,min=0,custom=dict(lineWidth=2,fillOpacity=9,drawStyle="line",showPoints="never"))
    p["options"]=dict(tooltip=dict(mode="multi",sort="desc"),legend=dict(displayMode="list",placement="bottom",showLegend=True))
def save(b):
    (root/("overview.json" if b['uid']=="swap-overview" else "trace.json")).write_text(json.dumps(b,ensure_ascii=False,indent=2)+"\n")
b=board("swap-overview","SwapPulse · 三机房运行总览")
stat("在线站点","sum(swap_station_connections)",0)
stat("累计换电","max(swap_ledger_rows)",4)
stat("待业务回执","sum(swap_outbox_pending)",8,True)
stat("备用连接","sum(swap_backup_connections)",12)
stat("活跃消费者","sum(swap_consumer_ready)",16)
stat("触发中告警",'count(ALERTS{alertstate="firing"}) or vector(0)',20,True)
times("三机房 · 专线分布",[("sum by(site)(swap_station_connections)","机房 {{site}}")],0,4)
times("每秒处理量 · 含重试",[('sum by(stage)(rate(swap_stage_events_total{stage=~"mqtt.publish|rabbitmq.publish|postgres.commit|station.receipt",result="ok"}[1m]))','{{stage}}')],12,4,"ops")
times("业务回执延迟 · 首发至确认",[('histogram_quantile('+q+',sum by(le)(rate(swap_ack_seconds_bucket[2m])))',label) for q,label in [("0.5","P50"),("0.95","P95"),("0.99","P99")]],0,12,"s")
times("分区队列与站端待发",[("max by(partition)(swap_queue_depth)","队列 {{partition}}"),("sum(swap_outbox_pending)","待回执")],12,12)
times("集群节点 · 在线副本",[('sum by(component)(max by(component,member)(swap_member_ready))','{{component}}')],0,20)
times("每阶段延迟 · P95",[('histogram_quantile(0.95,sum by(stage,le)(rate(swap_stage_duration_seconds_bucket[2m])))','{{stage}}')],12,20,"s")
times("虚拟机 · CPU 与内存",[("100*(1-rate(swap_vm_idle_ticks_total[1m])/rate(swap_vm_cpu_ticks_total[1m]))","CPU"),("100*(1-swap_vm_available_bytes/swap_vm_total_bytes)","内存")],0,28,"percent")
times("容器内存 · Top 6",[("topk(6,swap_container_memory_bytes)","{{service}}")],12,28,"bytes")
times("容器 CPU · 单核百分比",[("topk(6,rate(swap_container_cpu_microseconds_total[1m])/10000)","{{service}}")],0,36,"percent")
times("告警与上报错误",[('sum by(alertname)(ALERTS{alertstate="firing"}) or vector(0)',"{{alertname}}"),('sum(increase(swap_stage_events_total{result="error"}[1m])) or vector(0)',"每分钟错误")],12,36)
times("中间件 · 主库与队列",[("sum(patroni_primary)","PG 主库"),("sum(rabbitmq_queue_messages_ready)","Rabbit 待处理"),("sum(etcd_server_has_leader)","etcd 有主节点")],0,44)
times("监控通道 · 近期丢弃",[('sum(increase(otelcol_exporter_send_failed_spans_total[2m])) or vector(0)',"跨度发送失败"),('sum(increase(otelcol_exporter_send_failed_log_records_total[2m])) or vector(0)',"日志发送失败")],12,44)
times("对账与异常隔离",[("max(swap_open_dead_letters)","未处理"),("max(swap_reconcile_mismatch)","账本差异"),("sum(swap_commit_circuit_open)","熔断")],0,52)
times("独立告警接收器",[("swap_alert_received","已接收"),("swap_alert_pending","外发待重试"),("swap_alert_sent","已外发")],12,52)
p=panel(b,"Loki · 近期应用日志",0,60,24,10,"logs",loki)
p['targets']=[dict(datasource=loki,refId="A",expr='{service_name=~"swap-.+"}',maxLines=60,queryType="range")]
p['options']=dict(showTime=True,wrapLogMessage=True,sortOrder="Descending")
save(b)
b=board("swap-trace","SwapPulse · 单笔换电追踪")
b['refresh']=""
b['time']={"from":"now-6h","to":"now"}
b['templating']=dict(list=[dict(name=n,label=l,type="textbox",query="",current=dict(text="",value=""),hide=0) for n,l in [("swap","流水号"),("trace","Trace ID")]])
p=panel(b,"Tempo · 各环节实际耗时",0,0,24,14,"traces",tempo)
p['targets']=[dict(refId="A",queryType="traceql",query="$trace",tableType="traces",filters=[],datasource=tempo)]
p=panel(b,"Loki · 按流水号查询",0,14,24,12,"logs",loki)
p['targets']=[dict(datasource=loki,refId="A",expr='{service_name=~"swap-.+"} |= "$swap"',maxLines=100,queryType="range")]
p['options']=dict(showTime=True,wrapLogMessage=True,sortOrder="Ascending")
save(b)
