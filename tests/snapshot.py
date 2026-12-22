"""从实测 JSON 生成无需启动服务即可阅读的流水追踪快照。"""
import datetime as dt
import html
import json
from pathlib import Path

out=Path("reports")
def read(name):
    return json.loads((out/(name+".json")).read_text())
def esc(s):
    return html.escape(str(s))
def china(iso):
    v=dt.datetime.fromisoformat(iso.replace("Z","+00:00"))
    return v.astimezone(dt.timezone(dt.timedelta(hours=8))).strftime("%Y-%m-%d %H:%M:%S")
def render():
    data=read("trace")
    stats=read("monitor")
    batch=read("baseline")["batches"][0]
    alarms=read("alerts")
    assert stats["trace"]["id"]==data["id"] and alarms["passed"] and batch["countDelta"]==sum(batch["stationReceipts"])==batch["ledger"]["rows"]
    spans=[s for group in data["tempo"]["batches"] for scope in group["scopeSpans"] for s in scope["spans"]]
    logs=sorted((int(t),line) for g in data["loki"]["data"]["result"] for t,line,*_ in g["values"])
    start=min(int(s["startTimeUnixNano"]) for s in spans)
    duration=max(int(s["endTimeUnixNano"]) for s in spans)-start
    titles=dict(zip("station.created mqtt.publish ingress.receive rabbitmq.publish rabbitmq.consume postgres.commit worker.ack station.receipt board.signalr".split(),
                    "创建流水 MQTT上报 网关接收 队列发布 消费取件 账本提交 发布回执 站端收到回执 大屏推送".split()))
    rows=[]
    for s in sorted(spans,key=lambda x:int(x["startTimeUnixNano"])):
        attrs={a["key"]:a["value"] for a in s["attributes"]}
        instance=esc(attrs["swap.instance"]["stringValue"])
        begin=int(s["startTimeUnixNano"])
        elapsed=int(s["endTimeUnixNano"])-begin
        rows.append(f'<div class="row"><div>{esc(titles[s["name"]])}<small>{instance}</small></div>'
                    f'<div class="rail"><i style="left:{100*(begin-start)/duration:.4f}%;width:{100*elapsed/duration:.4f}%"></i></div>'
                    f'<span>{elapsed/1e6:.3f} ms</span></div>')
    loglines="".join("<code>"+esc(line)+"</code>" for _,line in logs)
    text=f"""<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>SwapPulse V14 · 验收快照</title>
<style>
*{{box-sizing:border-box}}body{{background:#0a1624;color:#e7f0f6;font:15px/1.65 system-ui;margin:0}}main{{max-width:1080px;margin:auto;padding:36px 5%}}
h1,h2,p{{margin:0 0 12px}}h1{{font-size:29px}}h2{{font-size:19px}}small,p{{color:#a3b7cc}}small{{display:block}}a,b,strong{{color:#66dfce}}
section{{border:1px solid #284258;background:#102235;border-radius:14px;padding:22px;margin:17px 0}}.row{{display:grid;grid-template-columns:120px 1fr 110px;align-items:center;border-top:1px solid #263849;padding:7px 0}}
.rail,i{{background:#263e54;border-radius:5px;height:9px;position:relative}}i{{position:absolute;min-width:3px;background:#66dfce}}span{{text-align:right;font-variant-numeric:tabular-nums}}
code{{display:block;border-top:1px solid #254258;padding:10px 0;color:#b3d5e0}}main{{overflow-wrap:anywhere}}summary{{cursor:pointer}}@media(max-width:560px){{section{{padding:14px}}.row{{grid-template-columns:95px 1fr 88px;font-size:13px}}}}
</style><main><b>SWAPPULSE　/　V14.0　 ·　离线验收快照</b>
<h1>一笔换电如何出现在大屏上</h1>
<p>站点 {data["station"]}　 网关 {"AB"[data["gateway"]]}　 {esc(data["worker"])}　 北京时间 {china(data["written"])}</p>
<section><h2>处理时序 · {len(spans)} 段</h2>
<small>流水号　{esc(data["id"])}<br>Trace ID　{esc(data["traceId"])}</small>
<p>从创建至最后一段结束约 {duration/1e6:.1f} ms。站端回执和不同大屏副本的推送各自完成。横轴按相对时间排列，极短的操作用细线标记。</p>
{''.join(rows)}<details><summary>展开这笔流水的 {len(logs)} 条 Loki 日志</summary>{loglines}</details></section>
<section><h2>另一次全站上报 · 已对账</h2>
<strong>{batch["client"]["confirmed"]:,} 笔业务回执　 /　{batch["ledger"]["rows"]:,} 笔入账</strong>
<p>四组分别收到 {'、'.join(format(n,',') for n in batch["stationReceipts"])} 份回执。两个网关分别处理 {batch["ledger"]["gateways"][0]:,} 和 {batch["ledger"]["gateways"][1]:,} 笔。虚拟机时钟漂移 {batch["client"]["clockDriftMs"]} ms，批次只作功能验收。</p></section>
<section><h2>网关 B 告警演练 · 已恢复</h2><p>本地收件箱收到通知的北京时间</p>
<b>{china(alarms["firing"]["at"])}</b>　{esc(alarms["firing"]["annotations"]["summary"])}<br>
<b>{china(alarms["resolved"]["at"])}</b>　网关恢复</section>
<p>本页为验收时保存的数据。<a href="http://127.0.0.1:5410/monitor.html">看实时流水</a>　 <a href="http://127.0.0.1:3411/d/swap-overview">打开 Grafana</a></p></main></html>"""
    (out/"换电追踪快照.html").write_text(text)
if __name__=="__main__":render()
