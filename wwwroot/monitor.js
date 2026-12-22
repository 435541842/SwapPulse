"use strict";
const $=id=>document.getElementById(id);
const create=(tag,value)=>{const el=document.createElement(tag);el.textContent=value;return el};
const fmt=t=>new Date(t).toLocaleTimeString("zh-CN",{hour12:false,timeZone:"Asia/Shanghai"});
const titles={"station.created":"站端创建","mqtt.publish":"MQTT 上报","ingress.receive":"网关接收","rabbitmq.publish":"仲裁队列发布","rabbitmq.consume":"消费者取件","postgres.commit":"账本提交","worker.ack":"发布回执","station.receipt":"站端接收回执","board.signalr":"大屏推送"};
async function read(path){
  const r=await fetch(path,{cache:"no-store",signal:AbortSignal.timeout(9500)});
  if(!r.ok)throw Error(r.status===404?"账本中没有该流水，请检查完整流水号":"服务暂时不可用，请稍后重试");
  return r.json();
}
let ticket=0;
function paint(d){
  const spans=(d.tempo?.batches||d.tempo?.resourceSpans||[]).flatMap(b=>(b.scopeSpans||b.instrumentationLibrarySpans||[]).flatMap(s=>s.spans||[]));
  const records=(d.loki?.data?.result||[]).flatMap(x=>x.values||[]).sort((a,b)=>Number(a[0])-Number(b[0]));
  $("meta").textContent="站点 "+d.station+"　网关 "+(d.gateway===0?"A":"B")+"　"+d.worker+"　入库 "+fmt(d.written)+"　Trace ID  "+(d.traceId||"未记录");
  $("detail").hidden=!d.traceId;
  const at=Date.parse(d.written);
  $("detail").href="http://127.0.0.1:3411/d/swap-trace?"+new URLSearchParams({"var-swap":d.id,"var-trace":d.traceId,from:at-900000,to:at+900000});
  $("trace").replaceChildren();$("logs").replaceChildren();
  spans.sort((a,b)=>Number(a.startTimeUnixNano)-Number(b.startTimeUnixNano));
  const start=Number(spans[0]?.startTimeUnixNano),dur=Math.max(1,...spans.map(s=>Number(s.endTimeUnixNano)-start));
  for(const s of spans){
    const node=create("div","");node.className="stage";
    const source=s.attributes?.find(a=>a.key==="swap.instance")?.value.stringValue||"";
    const bar=create("em",""),fill=create("i",""),elapsed=s.endTimeUnixNano-s.startTimeUnixNano;
    fill.style.width=elapsed/dur*100+"%";fill.style.marginLeft=(s.startTimeUnixNano-start)/dur*100+"%";
    if(s.status?.code===2||s.status?.code==="STATUS_CODE_ERROR")fill.style.background="var(--amber)";
    bar.append(fill);node.title=s.name;
    node.append(create("span",titles[s.name]||s.name),create("small",source),bar,create("span",(elapsed/1e6).toFixed(2)+" ms"));
    $("trace").append(node);
  }
  for(const [ts,line] of records){
    const item=create("div","");item.append(create("b",fmt(Number(ts)/1e6)),create("code",line));$("logs").append(item);
  }
  $("logCount").textContent=records.length+" 条";
  if(!records.length)$("logs").textContent="暂无相关日志，可能仍在导出或已超出保留期。";
  if(!spans.length)$("trace").textContent="暂无链路，可能仍在导出或已超出保留期。";
  return spans.some(s=>s.name==="station.receipt")&&records.length>0;
}
async function find(id,attempt=0){
  const token=++ticket;id=id.trim();
  if(!attempt){
    for(const name of ["trace","logs","logCount"])$(name).replaceChildren();
    $("detail").hidden=true;$("meta").textContent="正在查询…";$("id").value=id;
  }
  try{
    if(!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id))throw Error("请输入带连字符的完整换电流水号");
    const d=await read("/api/track/"+id);
    if(token!==ticket)return;
    history.replaceState(null,"","?id="+id);
    if(!paint(d)&&attempt<4)setTimeout(()=>{if(ticket===token)find(id,attempt+1)},3000);
  }catch(e){if(ticket===token)$("meta").textContent=e.message}
}
async function recent(){
  const token=++ticket;
  try{
    const rows=(await read("/api/overview")).recent;
    if(token!==ticket)return;
    if(!rows?.length)throw Error("暂无换电流水");
    find(rows.at(-1).sequence);
  }catch(e){if(token===ticket)$("meta").textContent=e.message}
}
async function alerts(){
  try{
    const list=await read("/api/alerts");$("alerts").replaceChildren();
    for(const a of list.slice(0,20)){
      const item=create("div",""),state=create("b",a.status==="firing"?"触发":"恢复");
      state.className=a.status;item.append(state,create("small",fmt(a.at)),create("div",a.annotations.summary||a.labels.alertname));$("alerts").append(item);
    }
    if(!list.length)$("alerts").textContent="暂无告警通知";
  }catch{$("alerts").textContent="收件箱暂时不可用"}
}
document.querySelector("form").onsubmit=e=>{e.preventDefault();find($("id").value)};
$("id").oninput=()=>{ticket++};
$("recent").onclick=recent;
const key=new URLSearchParams(location.search).get("id");
if(key)find(key);else recent();
alerts();setInterval(alerts,5000);
