// 大屏入口。底部 SignalR 收到 frame 后调用 render，所有图表使用同一份服务端快照。
import { drawMap, updateMap, select } from "./map.js";
const $ = (id) => document.getElementById(id),
  fmt = (x) => x.toLocaleString("en-US"),
  put = (id, v) => ($(id).textContent = v);
// 按北京时间显示 Unix 秒，避免访问者所在时区改变日期与排行的对应关系。
const pad = (n) => String(n).padStart(2, "0"),
  date = (t) => new Date((t + 28800) * 1000).toISOString(),
  time = (t) => date(t).slice(11, 19);
let frame,
  stations,
  city = false,
  day = 0,
  hover = null,
  connected = false;
// 站点目录和地图边界只加载一次，实时帧只带站号和统计结果。
const [list, geo] = await Promise.all(
  ["api/stations", "china.json"].map(async (p) => {
    const res = await fetch("/" + p);
    if (p === "china.json" && res.status === 204) return null;
    if (!res.ok) throw new Error(p + " HTTP " + res.status);
    return res.json();
  }),
);
stations = list;
drawMap(geo, list);
function tabs(id, fn) {
  const buttons = [...$(id).children];
  buttons.forEach(
    (b, i) =>
      (b.onclick = () => {
        buttons.forEach((x) => x.setAttribute("aria-pressed", x === b));
        fn(i);
      }),
  );
}
tabs("by", (v) => {
  city = v;
  rank();
});
tabs("period", (v) => {
  day = v;
  hover = null;
  chart();
});
// 根据页签选择省份或城市，取前八项。条形长度相对于当前第一名，右侧数字为实际次数。
function rank() {
  const rows = (city ? frame.cities : frame.regions).slice(0, 8);
  $("ranks").innerHTML = rows
    .map(
      (r, i) =>
        "<button><em>" +
        pad(i + 1) +
        "</em><span>" +
        r.name +
        '</span><div class="meter"><div style="width:' +
        (r.count / Math.max(1, rows[0].count)) * 100 +
        '%"></div></div><b>' +
        fmt(r.count) +
        "</b></button>",
    )
    .join("");
  [...$("ranks").children].forEach(
    (b, i) => (b.onclick = () => select(city ? "city" : "province", rows[i].name)),
  );
}
let latest = "";
// 流水只展示最近若干条。首条记录与可见行数没有变化时保留原 DOM，避免重复播放动画。
function feed() {
  const n = Math.min(20, Math.max(5, Math.round($("rows").clientHeight / Math.max(32, innerWidth * 0.027))));
  if (!frame.recent.length) {
    $("rows").textContent = "等待首笔换电入库…";
    return;
  }
  const first = frame.recent[0],
    key = first.stationId + "-" + first.sequence + "-" + n;
  if (latest === key) return;
  latest = key;
  $("rows").innerHTML = frame.recent
    .slice(0, n)
    .map((r, i) => {
      const s = stations[r.stationId - 1];
      return (
        '<button class="' +
        (i === 0 ? "incoming" : "") +
        '" title="' +
        s.city +
        s.name +
        '"><span><svg><use href="#bolt"/></svg>' +
        (r.replayed ? "<small>补</small>" : "") +
        s.city +
        s.name +
        "</span><b>" +
        Math.floor(r.seconds / 60) +
        "′" +
        pad(r.seconds % 60) +
        "″</b><time>" +
        time(r.at) +
        "</time></button>"
      );
    })
    .join("");
  [...$("rows").children].forEach((b, i) => (b.onclick = () => select("station", frame.recent[i])));
}
// 按设备像素比设置实际画布尺寸，后面的坐标计算仍使用 CSS 像素。
function canvas(id) {
  const el = $(id),
    c = el.getContext("2d"),
    w = el.clientWidth,
    h = el.clientHeight,
    d = Math.min(devicePixelRatio, 2);
  el.width = w * d;
  el.height = h * d;
  c.scale(d, d);
  return { c, w, h };
}
function curve(c, p, color, base, dash = false) {
  c.beginPath();
  p.forEach(([x, y], i) => {
    if (!i) c.moveTo(x, y);
    else {
      const [a, b] = p[i - 1],
        m = (a + x) / 2;
      c.bezierCurveTo(m, b, m, y, x, y);
    }
  });
  c.lineWidth = dash ? 1.4 : 2;
  c.strokeStyle = color;
  c.setLineDash(dash ? [4, 4] : []);
  c.stroke();
  c.setLineDash([]);
  if (base) {
    c.lineTo(p.at(-1)[0], base);
    c.lineTo(p[0][0], base);
    const g = c.createLinearGradient(0, 0, 0, base);
    g.addColorStop(0, color + "45");
    g.addColorStop(1, color + "01");
    c.fillStyle = g;
    c.fill();
  }
}
// 顶部小图只表示近期变化。今日数和累计数直接取自快照，不能用可见流水条数推算。
function sparks() {
  let total = 0;
  const a = frame.live.current;
  [
    a.slice(-30),
    a.map((x) => (total += x)),
    a.slice(-20),
    frame.recent.length > 1 ? frame.recent.map((r) => r.seconds).reverse() : [0, 0],
  ].forEach((values, index) => {
    const id = "s" + (index + 1),
      { c, w, h } = canvas(id);
    if (!w) return;
    const color = getComputedStyle($(id)).getPropertyValue("--accent").trim(),
      lo = Math.min(...values),
      hi = Math.max(...values);
    const pts = values.map((v, i) => [
      (i * (w - 4)) / (values.length - 1) + 2,
      h * 0.8 - ((v - lo) / Math.max(1, hi - lo)) * h * 0.68,
    ]);
    if (index === 2) {
      pts.forEach(([x, y], i) => {
        c.fillStyle = i === pts.length - 1 ? color : color + "ae";
        c.fillRect(x - 1, y, w / 30, h - y);
      });
    } else {
      curve(c, pts, color, h);
      c.fillStyle = color;
      c.beginPath();
      c.arc(...pts.at(-1), 2.3, 0, Math.PI * 2);
      c.fill();
    }
  });
}
// 数据已在 Board.Snapshot 分桶。current、previous 对齐两个相邻时段，step 的单位是秒。
function chart() {
  const { c, w, h } = canvas("chart"),
    data = [frame.live, frame.hour, frame.day][day];
  put("chartUnit", ["次 / 秒", "次 / 分钟", "次 / 15分钟"][day]);
  const hi = Math.max(...data.current, ...data.previous),
    lo = Math.min(...data.current, ...data.previous);
  const unit = hi > 500 ? 100 : hi > 50 ? 5 : 1;
  const step = Math.max(1, Math.ceil((hi - lo) / 3.4 / unit) * unit);
  const bottom = Math.max(0, Math.floor(lo / step) * step),
    top = Math.max(bottom + step, Math.ceil(hi / step) * step);
  const font = Math.max(10.5, Math.min(16, w * 0.038)),
    l = font * (hi >= 1000 ? 3.1 : 2.45),
    r = w - 7,
    b = h - font * 2,
    t = font * 0.65;
  const x = (i) => l + (i * (r - l)) / (data.current.length - 1),
    y = (v) => b - ((v - bottom) * (b - t)) / (top - bottom);
  c.font = font + "px Arial";
  c.textBaseline = "middle";
  c.fillStyle = "#829ab1";
  c.textAlign = "right";
  for (let v = bottom; v <= top; v += step) {
    c.strokeStyle = "#24364a";
    c.setLineDash([3, 4]);
    c.beginPath();
    c.moveTo(l, y(v));
    c.lineTo(r, y(v));
    c.stroke();
    c.fillText(v, l - 6, y(v));
  }
  for (let i = 0; i <= 4; i++) {
    const k = Math.round((i * (data.current.length - 1)) / 4);
    c.textAlign = i === 4 ? "right" : i ? "center" : "left";
    c.fillText(
      time(data.end - (data.current.length - 1 - k) * data.step).slice(day ? 0 : 3, day ? 5 : 8),
      x(k),
      h - font * 0.6,
    );
  }
  const pts = (arr) => arr.map((n, i) => [x(i), y(n)]);
  curve(c, pts(data.previous), "#538bda", 0, true);
  curve(c, pts(data.current), "#38e7c2", b);
  const j =
    hover == null
      ? data.current.length - 1
      : Math.min(
          data.current.length - 1,
          Math.max(0, Math.round(((hover - l) / (r - l)) * (data.current.length - 1))),
        );
  const tip = document.querySelector(".tip");
  tip.hidden = hover == null;
  if (!tip.hidden) {
    tip.innerHTML =
      "截至 " +
      time(data.end - (data.current.length - 1 - j) * data.step).slice(0, 5) +
      "<br>本时段 <b>" +
      fmt(data.current[j]) +
      "</b><br>上时段 " +
      fmt(data.previous[j]);
    tip.style.left = (x(j) > w / 2 ? 4 : w - tip.offsetWidth - 4) + "px";
    c.strokeStyle = "#668497";
    c.beginPath();
    c.moveTo(x(j), t);
    c.lineTo(x(j), b);
    c.stroke();
  }
  c.fillStyle = "#6fffd9";
  c.shadowColor = "#3affde";
  c.shadowBlur = 8;
  c.beginPath();
  c.arc(x(j), y(data.current[j]), 3.1, 0, 7);
  c.fill();
}
$("chart").onpointermove = (e) => {
  hover = e.offsetX;
  chart();
};
$("chart").onpointerleave = () => {
  hover = null;
  chart();
};
function status() {
  const active = connected && frame.speed > 0;
  $("status").classList.toggle("warn", !active);
  $("live").classList.toggle("warn", !active);
  put(
    "state",
    !connected
      ? "重新连接中"
      : !frame.speed
        ? "模拟已暂停"
        : frame.speed === 1
          ? "实时更新"
          : frame.speed + "× 模拟中",
  );
  $("live").innerHTML = "<i></i>" + (active ? "LIVE" : connected ? "PAUSED" : "OFFLINE");
}
// 以整帧替换现有状态，重连后即便错过若干帧也不需要在浏览器补加差值。
function render(f) {
  frame = f;
  put("edgeBoard",f.board);
  document.body.dataset.board=f.board;
  const online = f.totalStations - f.offline,
    free = online - f.busy,
    percent = ((online * 100) / f.totalStations).toFixed(2) + "%",
    avg = Math.round(f.meanSeconds);
  for (const [id, v] of Object.entries({
    today: fmt(f.today),
    totalCount: fmt(f.total),
    rate: fmt(f.lastMinute),
    avgM: Math.floor(avg / 60),
    avgS: pad(avg % 60),
    date: date(f.now).slice(0, 10).replaceAll("-", "."),
    clock: time(f.now),
    allStations: fmt(f.totalStations),
    free: fmt(free),
    busy: fmt(f.busy),
    offline: f.offline,
    onRate: percent,
    ignored: f.ignored,
    pending: f.pending,
    replays: f.replays,
  }))
    put(id, v);
  $("onBar").style.width = percent;
  let offset = 0;
  [free, f.busy, f.offline].forEach((a, i) => {
    const n = (a * 100) / f.totalStations,
      s = $("wheel").querySelectorAll("circle")[i + 1];
    s.setAttribute("stroke-dasharray", Math.max(0, n - 0.62) + " 100");
    s.setAttribute("stroke-dashoffset", -offset);
    offset += n;
  });
  for (const b of $("speed").children) b.setAttribute("aria-pressed", +b.dataset.speed === f.speed);
  metrics(f);
  status();
  rank();
  feed();
  updateMap(f);
  if (f.live) {
    chart();
    sparks();
  }
}
$("control").onclick = () => {
  $("notice").textContent = "";
  $("modal").showModal();
};
$("closeModal").onclick = () => $("modal").close();
$("modal").onclick = (e) => {
  const box = $("modal").getBoundingClientRect();
  if (
    e.target === $("modal") &&
    (e.clientX < box.left || e.clientX > box.right || e.clientY < box.top || e.clientY > box.bottom)
  )
    $("modal").close();
};
// 压测进度按业务回执数计算。queued 只包括待领取消息，pending 还包括等待回执的在途消息。
// 站端回执与账本分别核验。同一批次只在回执齐全后读取一次，掉线恢复时可重试。
let checkingRun,
  requested,
  submitting = false;
async function verifyLedger(test, count) {
  if (checkingRun === test.run) return;
  checkingRun = test.run;
  put("proof", "正在核对数据库明细…");
  try {
    const res = await fetch("/api/batches/" + test.run);
    if (!res.ok) throw new Error();
    const d = await res.json();
    if (checkingRun !== d.run) return;
    const valid = d.rows === count && d.uniqueIds === count && d.stations === count;
    const warning = d.lastWriteMs > test.lastReceiptUtcMs + 1 || test.clockDriftMs >= 50;
    put(
      "proof",
      valid
        ? "账本已核对 · " +
            fmt(d.stations) +
            " 站 · " +
            fmt(d.uniqueIds) +
            " 笔唯一流水" +
            (warning ? " · 计时需复核" : " · " + d.workers + " 个消费者")
        : "账本与站点回执不一致",
    );
    $("proof").classList.toggle("warning", !valid || warning);
  } catch {
    if (checkingRun === test.run) {
      checkingRun = undefined;
      put("proof", "账本查询失败，等待重试");
    }
  }
}
function metrics(f) {
  const status = f.fleet,
    test = status?.test;
  put("sOnline", status ? fmt(status.connected) + " / " + fmt(f.totalStations) : "未连接");
  put("sPending", status ? fmt(status.pending) : "—");
  put("sQueue", f.pipe?.ready ? fmt(f.pipe.queued) : "未连接");
  put("sWorkers", f.pipe?.ready ? f.pipe.workers + " / " + f.topology.expectedWorkers : "—");
  put("sRedis", f.cache ? "在线" : "回源数据库");
  put("sRun", test ? fmt(test.confirmed) + " / " + fmt(f.totalStations) : "尚未测试");
  const ready =
    status?.connected === f.totalStations && f.pipe?.ready && f.topology.partitions.every((x) => x.workers > 0);
  if (requested && (test?.run === requested || f.topology.canStart)) requested = null;
  const waiting = requested || submitting;
  for (const id of ["outage", "outage1000", "burst"]) $(id).disabled = !f.topology.canStart || !!waiting;
  const cool = f.topology.cooldown;
  put("burst", waiting ? "正在准备…" : cool ? "冷却 " + cool + " 秒" : "发送 " + fmt(f.totalStations) + " 笔");
  if (test?.confirmed === f.totalStations && !waiting) verifyLedger(test, f.totalStations);
  else {
    checkingRun = undefined;
    $("proof").classList.remove("warning");
    put(
      "proof",
      test || waiting ? "收到全站回执后自动核对数据库明细。" : "本地压测产生的记录会计入换电总数。",
    );
  }
  $("duplicate").disabled = !status?.returns;
  $("progress").style.width = ((test?.confirmed || 0) * 100) / f.totalStations + "%";
  put(
    "runKey",
    waiting
      ? "正在准备四组站端"
      : test
        ? "批次 " +
          test.run.slice(0, 8) +
          " · " +
          (test.confirmed === f.totalStations ? "全部入库" : "等待回执")
        : f.topology.canStart
          ? "全部站点在线，可开始压测"
          : "正在等待站点与消费者就绪",
  );
  for (const [id, key] of [
    ["pub", "published"],
    ["confirmed", "confirmed"],
    ["bad", "failed"],
  ])
    put(id, test ? fmt(test[key]) : "—");
  const ms = (n) => (n >= 1000 ? (n / 1000).toFixed(2) + " s" : n.toFixed(1) + " ms");
  put("launch", test?.attempts ? ms(test.launchSpanMs) : "—");
  put("peak", test?.attempts ? fmt(test.maxInflight) : "—");
  put("skew", test?.attempts === f.totalStations ? ms(test.nodeSkewMs) : "—");
  put("mqttTime", test && test.published + test.failed === f.totalStations ? ms(test.pubAckMs) : "—");
  $("fleetNodes").innerHTML = f.topology.fleets
    .map(
      (n) =>
        `<div><span>F${n.index + 1}</span><span>${n.first}–${n.last}</span><span>${n.reachable ? fmt(n.connected) : "失联"}</span><span>${n.reachable ? fmt(n.pending) : "—"}</span><span>${test && n.reachable ? fmt(n.confirmed) : "—"}</span></div>`,
    )
    .join("");
  const {readyGateways:gates,gateways,partitions} = f.topology;
  put("sGate", gates + " / 2");
  put("retry",test ? fmt(test.retries) : "—");
  $("gatewayStatus").classList.toggle("warn",gates<2);
  $("gateNodes").innerHTML = gateways.map((g,i) =>
    `<div class="${g.ready ? 'up':'down'}"><i></i> 网关 ${i?'B':'A'} · ${g.lanes}/20 路 · ${g.ready?'在线':g.pausedSeconds?'演练中':'未就绪'}</div>`
  ).join("");
  const seconds=gateways[1].pausedSeconds;
  put("drill",seconds?"恢复网关 B":"断开 B · 90 秒");
  $("drill").disabled = !seconds && (gates!==2 || waiting || f.topology.fleets.some(x=>x.reserved));
  put("drillState",seconds ? (gateways[1].lanes?"正在断开订阅":gateways[0].ready?"网关 A 接管全部站点":"网关 A 未就绪")+" · "+seconds+" 秒后恢复" :
        gates===2 ? partitions.map(p=>"队列 "+(p.index+1)+" 待取 "+fmt(p.queued)).join("　") :
        gates===1?"单网关运行，等待另一台恢复":"接入中断，站端保留待发流水");
  put("elapsed", test?.confirmed === f.totalStations ? ms(test.roundTripMs) : "—");
  put("p95", test?.confirmed ? ms(test.p95Ms) : "—");
  document.querySelector("footer").classList.toggle("degraded", !ready || !f.cache || gates<2);
}
// 按钮只发操作请求，实际运行状态由后续快照确认。HTTP 409 表示本轮仍不允许启动。
async function control(action, speed = 1) {
  if(location.protocol!=="https:"){
    put("notice","当前为只读入口，");
    const link=document.createElement("a");link.href="/ops.html"; link.textContent="进入运维中心登录";link.style.color="var(--mint)";$("notice").append(link);
    return;
  }
  if (action === "burst") {
    submitting = true;
    $("burst").disabled = true;
    put("notice", "正在等待四组站端就绪…");
  }
  try {
    // 只有全站发令支持幂等重试。网关断开时用原请求编号重查，避免第二个批次。
    const requestId = action === "burst" ? crypto.randomUUID() : undefined;
    const send = () => fetch("/api/simulation", {
      method:"POST", headers:{"Content-Type":"application/json","X-Swap-Intent":"control"},
      body:JSON.stringify({action,speed,requestId}),signal:AbortSignal.timeout(12000)
    });
    let res;
    try {res = await send();} catch(e) {if (!requestId) throw e;}
    if(requestId && (!res || res.status>=500)) {
      await new Promise(resolve=>setTimeout(resolve,2200));
      res=await send();
    }
    if (!res.ok) {
      if([401,403].includes(res.status)){
        put("notice","需要操作权限，");const a=document.createElement("a");a.href="/ops.html";a.textContent="登录运维中心";a.style.color="var(--mint)";$("notice").append(a);return;
      }
      put("notice", res.status === 409 ? await res.json() : "操作暂不可用，请检查服务");
      return;
    }
    if (action === "burst") requested = (await res.json()).run;
    if (action === "pauseGate" || action === "resumeGate") { put("notice",""); return; }
    put(
      "notice",
      action === "burst"
        ? ""
        : action === "duplicate"
          ? "已提交同一流水号，请看拦截计数"
          : action.startsWith("outage")
            ? "已发出断网指令，20 秒后自动重连"
            : speed
              ? "日常上报频率 " + speed + "×"
              : "日常上报已暂停，仍可单独压测",
    );
  } catch {
    put("notice", "操作未完成，请检查服务后重试");
  } finally {
    if (action === "burst") submitting = false;
  }
}
$("drill").onclick = () => control(frame.topology.gateways[1].pausedSeconds ? "resumeGate" : "pauseGate");
$("results").onclick = $("control").onclick;
for (const b of $("speed").children) b.onclick = () => control("speed", +b.dataset.speed);
for (const a of ["duplicate", "outage", "outage1000", "burst"]) $(a).onclick = () => control(a);
$("full").onclick = async () => {
  if (document.fullscreenElement) await document.exitFullscreen();
  else await document.documentElement.requestFullscreen();
};
document.onfullscreenchange = () =>
  $("full")
    .querySelector("use")
    .setAttribute("href", document.fullscreenElement ? "#collapse" : "#expand");
function unavailable() {
  put("edgeBoard","重连中");
  connected = false;
  if (frame) status();
  put("state", "数据更新中断");
}
// 与 Program.cs 的 /live 路由对应。内置重连次数耗尽时由 onclose 再次尝试。
const conn = new signalR.HubConnectionBuilder()
  .withUrl("/live", {skipNegotiation:true,transport:signalR.HttpTransportType.WebSockets})
  .withAutomaticReconnect([0, 1500, 3000, 5000])
  .build();
let lastFrame = Date.now();
conn.on("frame", (f) => {
  lastFrame = Date.now();
  connected = true;
  render(f);
});
// 后端读库失败和浏览器断线时都保留上一帧，并提示更新中断。
conn.on("stale", unavailable);
conn.onreconnecting(unavailable);
conn.onclose(() => {
  unavailable();
  setTimeout(start, 2000);
});
async function start() {
  try {
    await conn.start();
  } catch {
    unavailable();
    setTimeout(start, 2000);
  }
}
start();
// 即使网络未断开，长时间收不到快照也要提醒用户避免误读旧数据。
setInterval(() => {
  if (Date.now() - lastFrame > 6000) unavailable();
}, 3000);
new ResizeObserver(() => {
  if (frame) {
    chart();
    sparks();
    feed();
  }
}).observe($("graph"));

// 历史面板按需查账本。首发失败与业务完成分栏，避免把超时重传误认为漏单。
let historyRows = [];
const localDate = (ms) => date(ms/1000).slice(0,19).replace("T"," ");
function renderHistory() {
  const rows=historyRows;
  const count=rows.filter(r=>r.rows===r.expected).length;
  put("summary",rows.length ? "最近 "+rows.length+" 批 · 已入库 "+fmt(rows.reduce((n,r)=>n+r.rows,0))+" 笔 · "+count+" 批完整" : "还没有已发令的批次");
  $("download").disabled=!rows.length;
  $("records").innerHTML=rows.map((r,index)=>{
    const t=r.metrics, complete=r.rows===r.expected;
    const both=r.gateways.every(n=>n>0), aShare=r.gateways[0]/Math.max(1,r.rows)*100;
    const label=r.rows===0?"等待入库":both?"双网关":r.gateways[0]?"网关 A":"网关 B";
    return `<details ${!index?"open":""}>
      <summary>
        <strong>${localDate(r.started).slice(5)}</strong><code>${r.run.slice(0,8)}</code>
        <span class="pathTag">${label}</span>
        <b class="${complete?"good":"warn"}">${fmt(r.rows)} / ${fmt(r.expected)}</b>
      </summary>
      <div class="archiveBody">
        <div class="shareLabel"><span>网关 A　${fmt(r.gateways[0])}</span><span>${fmt(r.gateways[1])}　网关 B</span></div>
        <div class="shares"><div style="width:${aShare}%"></div></div>
        <div class="archiveMetrics">
        ${[["队列 1 / 2",r.partitions.map(fmt).join(" / ")],["写入进程",r.workers],["业务回执",t?fmt(t.confirmed):"—"],["重试次数",t?fmt(t.retries):"—"],["在途峰值",t?fmt(t.maxInflight):"—"],["首发失败",t?fmt(t.failed):"—"],["回执 P95",t?(t.p95Ms/1000).toFixed(2)+" s":"—"],["全部回执",t?(t.roundTripMs/1000).toFixed(2)+" s":"—"]].map(([k,v])=>`<span>${k}<b>${v}</b></span>`).join("")}
        </div>
        <div class="archiveTail"><span class="${r.timingVerified?'good':'warn'}">${!t?"未记录完整计时":(r.timingVerified?"计时正常":"计时需复核")+" · 偏差 "+t.clockDriftMs+" ms"}</span><a href="/api/batches/${r.run}" target="_blank" rel="noopener">查阅账本 ↗</a></div>
      </div>
    </details>`;
  }).join("") || '<div class="empty">在「集群控制」发起全站上报后，可在这里核对分区和回执。</div>';
}
async function loadHistory() {
  $("refresh").disabled=true;
  try {
    const res=await fetch("/api/history",{cache:"no-store"});
    if (!res.ok) throw new Error();
    historyRows=await res.json();
    renderHistory();
  } catch { put("summary","暂时无法读取批次记录，请刷新"); }
  finally {$("refresh").disabled=false;}
}
$("history").onclick=()=>{$("archive").showModal();loadHistory();};
$("closeArchive").onclick=()=>$("archive").close();
$("refresh").onclick=loadHistory;
$("download").onclick=()=>{
  const head="批次号,北京时间,入库数,网关A,网关B,队列1,队列2,写入进程,业务回执,首发失败,重试次数,在途峰值,P95毫秒,全部回执毫秒,时钟偏差毫秒,计时校验";
  const lines=historyRows.map(r=>{
    const t=r.metrics;
    return [r.run,localDate(r.started),r.rows,...r.gateways,...r.partitions,r.workers,t?.confirmed,t?.failed,t?.retries,t?.maxInflight,t?.p95Ms,t?.roundTripMs,t?.clockDriftMs,r.timingVerified?"通过":"未验证"].join(",");
  });
  const a=document.createElement("a");
  a.href=URL.createObjectURL(new Blob(["\uFEFF",[head,...lines].join("\r\n")],{type:"text/csv;charset=utf-8"}));
  a.download="SwapPulse-V14-批次记录.csv";a.click();setTimeout(()=>URL.revokeObjectURL(a.href),2000);
};

// 健康探测独立于业务数据推送。集群选主时仍展示节点变化，旧探测过期后标记失联。
const haTitles = {PostgreSQL:"换电账本",etcd:"选主仲裁",RabbitMQ:"持久队列",EMQX:"站点接入",Redis:"大屏缓存"};
let lastSample,haWaiting=false,edgeSample;
async function heartbeat() {
  if(haWaiting) return;
  haWaiting=true;
  try {
    const r=await fetch("/api/ha",{cache:"no-store",signal:AbortSignal.timeout(6000)});
    if(!r.ok) throw Error();
    const h=await r.json(), ns=h.groups.flatMap(g=>g.nodes);
    if(h.sampled!==lastSample?.stamp) lastSample={stamp:h.sampled,at:performance.now()};
    if(performance.now()-lastSample.at>17000) throw Error();
    const number=ns.filter(n=>n.up).length+" / "+ns.length;
    put("haCount",number);put("haNumber",number);
    put("haTime","更新于 "+time(h.sampled));
    $("haOpen").className=h.ready?"good":"partial";
    $("servers").replaceChildren(...h.hosts.map(host=>{
      const box=document.createElement("div");
      const full=host.online===host.expected;
      box.className=full?"good":"partial";
      box.innerHTML='<strong><i></i><span></span></strong><b></b><small></small>';
      box.querySelector("span").textContent="机房 "+String.fromCharCode(64+host.server);
      box.querySelector("b").textContent=host.online+" / "+host.expected+" 就绪";
      const online=h.groups.find(g=>g.name==="Board").nodes.some(n=>n.name===host.board && n.up);
      box.querySelector("small").textContent=host.board+" · "+(online?"在线":"离线");
      box.insertAdjacentHTML("beforeend",'<div class="distribution"><strong>—</strong><em>站点连接</em><div><i></i></div><small>接入探测中</small></div>');
      box.title=host.services.join(" · ");
      return box;
    }));
    drawRoutes();
    $("haRows").replaceChildren(...h.groups.filter(g=>g.name!=="Board").map(g=>{
      const row=document.createElement("section");
      row.innerHTML='<div class="haLine"><strong></strong><small></small><b></b></div><div class="haGrid"></div>';
      row.querySelector("strong").textContent=g.name;
      row.querySelector("small").textContent=haTitles[g.name];
      row.querySelector("b").textContent=g.detail;
      row.querySelector("b").className=g.ready?"good":"partial";
      for (const node of g.nodes) {
        const div=document.createElement("div");
        div.className=node.up?"good":"partial";
        div.innerHTML="<i></i><strong></strong><span></span>";
        div.querySelector("strong").textContent=node.name;
        div.querySelector("span").textContent=node.role;
        row.lastChild.appendChild(div);
      }
      return row;
    }));
  } catch {
    put("haTime","探测中断，正在重试");put("haCount","—");put("haNumber","—");
    $("haOpen").className="partial";$("haRows").replaceChildren();$("servers").replaceChildren();
  } finally {haWaiting=false;}
}
$("haOpen").onclick=()=>{$("haPanel").showModal();heartbeat();};
$("haClose").onclick=()=>$("haPanel").close();
heartbeat();setInterval(heartbeat,4000);


// 站端生成量来自四个模拟器本地，不依赖 PostgreSQL 可写，也不依赖 SignalR 当前会话。
function drawRoutes(){
  const e=edgeSample;
  document.querySelectorAll("#servers .distribution").forEach((d,i)=>{
    d.querySelector("strong").textContent=e?fmt(e.routes[i]):"—";
    d.querySelector("i").style.width=(e?e.routes[i]/100:0)+"%";
    d.querySelector("small").textContent=e?"备用 "+e.standby[i]+" / 4 条":"暂无遥测";
    d.classList.toggle("warn",Boolean(e && e.standby[i]<4));
  });
  for(const name of ["away","backupSent","backupConfirmed"])put(name,e?fmt(e[name]):"—");
}
let edgeBusy=false;
async function showEdge(){
  if(edgeBusy || !$("haPanel").open) return;
  edgeBusy=true;
  try{
    const r=await fetch("/api/edge",{cache:"no-store",signal:AbortSignal.timeout(4500)});
    if(!r.ok)throw Error();
    const e=await r.json();
    if(e.groups!==4)throw Error();
    edgeSample=e;
    put("edgeOnline",fmt(e.connected));put("edgeNew",fmt(e.generated));put("edgeWait",fmt(e.pending));
  }catch{edgeSample=null;for(const id of ["edgeOnline","edgeNew","edgeWait"])put(id,"—");}
  finally{drawRoutes();edgeBusy=false;}
}
$("haOpen").addEventListener("click",showEdge);
setInterval(showEdge,1800);
