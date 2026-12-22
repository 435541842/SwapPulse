"use strict";
const $=id=>document.getElementById(id), secure=location.protocol==="https:";
const num=n=>n.toLocaleString("zh-CN"), time=d=>new Date(d).toLocaleTimeString("zh-CN",{hour12:false});
const node=(tag,text="",cls="")=>{const n=document.createElement(tag);n.textContent=text;n.className=cls;return n};
function line(...cells){const r=node("div","","row");r.append(...cells);return r}
let who=null, device=null;
for(const [name,ports] of [["Grafana",[3411,3412]],["Prometheus",[9411,9413]],["Alertmanager",[9412,9414]]]){
  const links=ports.map((p,i)=>{const a=node("a",(i?"备用":"主站")+" ↗");a.href="http://127.0.0.1:"+p+"/";a.target="_blank";a.rel="noopener";return a});
  $("routes").append(line(node("strong",name),...links));
}
async function api(path,data){
  const res=await fetch("/api/"+path,{cache:"no-store",method:data?"POST":"GET",headers:data?{"Content-Type":"application/json","X-Swap-Intent":"control"}:{},body:data?JSON.stringify(data):undefined,signal:AbortSignal.timeout(9000)});
  if(!res.ok){
    if(res.status===401&&who)display(null);
    throw Error(({400:"报文不符合要求，请核对字段及分区。",401:"请重新登录。",404:"没有找到记录，请确认该日清单已导入。",403:"当前角色没有操作权限。",409:"记录已处理或操作冲突。",429:"操作过于频繁，请稍后重试。",503:"服务暂时不可用，请稍后刷新。"})[res.status]||"请求失败，状态码 "+res.status);
  }
  const body=await res.text();return body?JSON.parse(body):null;
}
const act=fn=>async e=>{e?.preventDefault();$("msg").textContent="";try{await fn()}catch(err){$("msg").textContent=err.message;if(e&&!$("msg").getBoundingClientRect().height)return;if(e)$("msg").scrollIntoView({block:"center"})}};
function display(user,person=""){
  who=user;const admin=user==="admin";
  $("identity").textContent=user?({admin:"管理员",operator:"操作员",viewer:"观察员"})[user]+" · "+person:"管理登录";
  $("account").hidden=$("out").hidden=!user;$("check").hidden=$("admin").hidden=!admin;
  $("login").hidden=!secure||!!user;$("tls").hidden=secure;
  if(secure)$("hint").textContent=user?(user==="viewer"?"可查看接入与账本核对结果。":"可返回全国大屏发起压测和网关演练。"):"使用个人密码和验证器动态码。首次使用请在项目目录执行 python3 ops/staff.py chen admin。";
  if(!user){for(const id of ["ledger","audit","dead","delivery","verdict","state","diff","orders","months","conflicts"])$(id).replaceChildren();resetDevice();$("search").reset();$("upload").value="";$("exceptions").textContent="订单冲突"}
}
async function refresh(){
  try{
    const s=await api("overview");
    $("fresh").textContent="更新于 "+time(Date.now());$("online").textContent=num(s.fleet.connected);
    $("total").textContent=num(s.total);$("pending").textContent=num(s.pending);$("gates").textContent=s.topology.readyGateways+" / 2";
    $("groups").replaceChildren(...s.topology.fleets.map(f=>{
      const box=node("div","站组 "+(f.index+1)+"　"+num(f.connected)+" / "+num(f.last-f.first+1));
      const bar=node("progress");bar.max=f.last-f.first+1;bar.value=f.connected;bar.setAttribute("aria-label","站组 "+(f.index+1)+" 在线数");box.append(bar);return box;
    }));
  }catch{$("fresh").textContent="连接中断，数据可能已过期"}
  try{
    const rows=await api("alerts");
    $("alerts").replaceChildren(...rows.slice(0,10).map(r=>{
      const on=r.status==="firing";
      return line(node("time",time(r.at)),node("strong",r.annotations.summary||r.labels.alertname),node("span",on?"触发":"恢复",on?"warn":"ok"));
    }));
    if(!rows.length)$("alerts").textContent="暂无告警记录";
  }catch{$("alerts").textContent="暂时无法读取告警"}
  if(!who)return;
  const r=await api("ops/status");if(!who||!r)return;
  const stale=Date.now()-Date.parse(r.at)>180000;
  $("verdict").className=r.mismatch||stale?"warn":"ok";$("verdict").textContent=time(r.at)+"　"+(r.mismatch?"发现账目差异":stale?"上一次对账已超过三分钟":"四项一致")+"　·　待处理异常 "+num(r.dead)+" 条";
  $("ledger").replaceChildren(...[["流水明细",r.ledger],["累计计数",r.counted],["站点汇总",r.station],["分钟汇总",r.minutes]].map(([name,value])=>{const x=node("div",name);x.append(node("b",num(value)));return x}));
  if(who==="admin"){
    const info=await api("ops/delivery");
    if(who==="admin")$("delivery").textContent="独立接收器已收 "+num(info.received)+" 条　·　"+(info.external?"外发待重试 "+num(info.pending)+" 条":"外部投递关闭");
  }
}
async function adminData(){
  if(who!=="admin")return;
  const [rows,bad]=await Promise.all([api("ops/audit"),api("ops/dead")]);if(who!=="admin")return;
  $("audit").replaceChildren(...rows.map(r=>line(node("time",time(r.at)),node("span",r.user),node("strong",r.action),node("span",r.board),node("span",r.status,r.status>=400?"warn":"ok"))));
  $("dead").replaceChildren(...bad.map(r=>{
    const box=node("details");box.append(node("summary","#"+r.id+"　分区 "+r.part+"　"+r.reason+"　"+(r.replayed?"已重投":"待处理")),node("pre",r.payload));
    if(!r.replayed){
      const edit=node("textarea"),send=node("button","确认重投");edit.placeholder="留空按原文重投，或粘贴修复后的 JSON 报文";edit.setAttribute("aria-label","修复报文");
      send.onclick=act(async()=>{
        const replacement=edit.value.trim()?JSON.parse(edit.value):null;
        if(!confirm("确认重投第 "+r.id+" 条异常记录？"))return;
        await api("ops/dead/"+r.id+"/replay",{replacement});await adminData();await refresh();
      });box.append(edit,send);
    }else box.append(node("p","流水号 "+r.swap));
    return box;
  }));
  if(!bad.length)$("dead").textContent="暂无异常消息";
  await loadOrders();
}
const phases={started:"进行中",interrupted:"中断",completed:"已完成",failed:"失败",cancelled:"已取消"};
const bj=d=>new Date(d).toLocaleString("zh-CN",{timeZone:"Asia/Shanghai",hour12:false});
async function loadOrders(){
  const params=new URLSearchParams({station:$("site").value||"0",order:$("order").value.trim()});
  const [rows,issues,months]=await Promise.all(["orders?"+params,"conflicts","partitions"].map(x=>api("ops/"+x)));
  if(who!=="admin")return;
  $("orders").replaceChildren(...rows.map(r=>{
    const title=node("strong",r.order);title.append(node("small",r.battery+" · "+bj(r.at*1000)+" · "+r.seconds+" 秒"),node("small",r.eventId));
    return line(node("span","#"+r.station),title,node("span",phases[r.status]||r.status,r.status==="completed"?"ok":"warn"));
  }));
  if(!rows.length)$("orders").textContent="没有匹配的订单";
  $("exceptions").textContent="近期订单冲突 · "+issues.length+" 条（最多显示 50 条）";
  $("conflicts").replaceChildren(...issues.map(r=>line(node("span","#"+r.station),node("strong",r.order+" · "+r.eventId),node("span",r.reason,"warn"))));
  const now=new Date(Date.now()+28800000);
  const limit=new Date(Date.UTC(now.getUTCFullYear(),now.getUTCMonth()-1,1));
  $("months").replaceChildren(...months.map(r=>{
    const box=line(node("strong",String(r.month)),node("span",r.cold?"已归档":"热分区",r.cold?"":"ok"));
    if(!r.cold&&r.month<limit.getUTCFullYear()*100+limit.getUTCMonth()+1){
      const move=node("button","归档");
      move.onclick=act(async()=>{if(confirm("确认将 "+r.month+" 转为冷分区？")){await api("ops/partitions/"+r.month+"/archive",{});await loadOrders()}});
      box.append(move);
    }
    return box;
  }));
}
$("search").onsubmit=act(loadOrders);
$("day").value=new Date(Date.now()+28800000).toISOString().slice(0,10);
$("day").onchange=()=>$("diff").replaceChildren();
async function compare(){
  const day=$("day").value;
  $("diff").replaceChildren();
  const r=await api("ops/source/"+day);
  if(who!=="admin"||day!==$("day").value)return;
  const reasons={missing:"平台缺失",unexpected:"平台多出",battery_mismatch:"电池编号不符"};
  $("diff").replaceChildren(node("p",r.reference+" · 差异 "+r.differences+" 笔"+(r.differences>100?"（仅列前 100 笔）":""),r.differences?"warn":"ok"),
    ...r.sample.map(x=>line(node("span","#"+x.station),node("strong",x.code),node("span",reasons[x.reason]))));
}
$("source").onsubmit=act(compare);
$("import").onclick=act(async()=>{
  const file=$("upload").files[0],day=$("day").value;
  if(!day||!file||file.size>25000000)throw Error("请选择业务日和不超过 25 MB 的 JSON 文件。");
  const rows=JSON.parse(await file.text());
  if(!Array.isArray(rows)||rows.length>100000)throw Error("请输入不超过 10 万条的数组。");
  if(!confirm("确认以 "+rows.length+" 笔完整订单替换 "+day+" 的对账清单？"))return;
  await api("ops/source/"+day,{reference:file.name,rows});$("upload").value="";await compare();
});
const modes={active:["disable","停用"],disabled:["enable","启用"],retired:["register","登记新设备"],pending:["activate","激活"]};
function showDevice(d){
  if(who!=="admin"||d.id!==Number($("station").value))return;
  device=d;$("toggle").hidden=false;$("retire").hidden=d.state!=="disabled";
  $("toggle").textContent=modes[d.state][1];
  $("state").textContent="#"+d.id+" · "+d.serial+" · "+({active:"已启用",disabled:"已停用",retired:"已退役",pending:"待激活"})[d.state];
}
function resetDevice(){device=null;$("toggle").hidden=$("retire").hidden=true;$("state").textContent=""}
$("station").oninput=resetDevice;
$("device").onsubmit=act(async()=>showDevice(await api("ops/devices/"+$("station").value)));
async function transition(retire){
  if(!device)return;
  const [mode,title]=retire?["retire","退役"]:modes[device.state],id=device.id;
  const serial=mode==="register"?prompt("请输入新设备的唯一序列号")?.trim():null;
  if((mode==="register"&&!serial)||!confirm("确认"+title+" · 站点 "+id+"？"))return;
  showDevice(await api("ops/devices/"+id+"/"+mode,{serial}));await adminData();
}
$("toggle").onclick=act(()=>transition(false));$("retire").onclick=act(()=>transition(true));
$("out").onclick=act(async()=>{await api("ops/logout",{});display(null)});
$("refresh").onclick=act(adminData);
$("check").onclick=act(async()=>{await api("ops/check",{});await refresh();await adminData()});
display(null);
(async()=>{
  if(secure)try{const me=await api("ops/me");display(me.user,me.person)}catch{}
  await act(adminData)();await act(refresh)();
  setInterval(()=>refresh().catch(err=>{$("msg").textContent=err.message}),5000);
})();
