// 底图和换电动画分两层绘制。底图只在布局、选择或热力值变化时重画。
import { groupStations, drawTiles } from "./tiles.js";
let grouped = false;
const $ = (id) => document.getElementById(id),
  map = $("map"),
  c = map.getContext("2d"),
  fx = $("events").getContext("2d");
let w,
  h,
  d,
  regions,
  stations,
  frame,
  points = [],
  focus,
  heat = false,
  scale = 1,
  dx = 0,
  dy = 0,
  drag,
  last = 0;
const pi = Math.PI,
  rad = pi / 180;
// 站点和省界共用圆锥投影。经纬度先换成平面坐标，再由 draw 缩放到画布。
function project([lon, lat]) {
  const a = (lon - 105) * 0.58 * rad,
    r = 80 * Math.pow(1.96 / Math.tan(pi / 4 + (lat * rad) / 2), 0.58);
  return [r * Math.sin(a), r * Math.cos(a)];
}
// 计算可见范围，在同一坐标系中绘制边界、站点和南海附图。
function draw() {
  if (!regions) return;
  w = map.clientWidth;
  h = map.clientHeight;
  d = Math.min(2, devicePixelRatio);
  for (const ctx of [c, fx]) {
    ctx.canvas.width = w * d;
    ctx.canvas.height = h * d;
    ctx.scale(d, d);
  }
  if (grouped) {
    points = drawTiles(c, regions, { w, h, scale, dx, dy, heat, focus, counts: frame?.regions || [] });
    return;
  }
  const k =
    Math.min((w * 0.935) / (bounds.r - bounds.l), (h - (w < 500 ? 94 : 106)) / (bounds.b - bounds.t)) *
    scale;
  const x0 = w / 2 - ((bounds.l + bounds.r) * k) / 2 + dx,
    y0 = h / 2 - ((bounds.t + bounds.b) * k) / 2 + dy + 6;
  const xy = ([x, y]) => [x0 + x * k, y0 + y * k];
  c.save();
  const max = Math.max(1, ...(frame?.regions || []).map((r) => r.count));
  const outline = new Path2D();
  for (const reg of regions) {
    const path = (reg.path = new Path2D());
    for (const line of reg.lines) {
      if (line[0][1] < 17.4) continue;
      line.forEach((v, i) => {
        const [x, y] = xy(project(v));
        if (i) path.lineTo(x, y);
        else path.moveTo(x, y);
      });
      path.closePath();
    }
    outline.addPath(path);
  }
  c.shadowColor = "#1be9ed55";
  c.shadowBlur = 24;
  c.fillStyle = "#123b52";
  c.fill(outline);
  c.shadowBlur = 0;
  c.save();
  c.translate(0, 5);
  c.strokeStyle = "#186181";
  c.lineWidth = 2.3;
  c.stroke(outline);
  c.restore();
  const gradient = c.createLinearGradient(0, 0, w, h);
  gradient.addColorStop(0, "#112d48");
  gradient.addColorStop(0.37, "#134562");
  gradient.addColorStop(0.72, "#095068");
  gradient.addColorStop(1, "#103751");
  for (const reg of regions) {
    const q = reg.key === focus?.province,
      ratio = Math.sqrt((frame?.regions.find((a) => a.name === reg.name)?.count || 0) / max);
    c.fillStyle = q
      ? "#0c907e"
      : heat
        ? "rgb(" + (19 + 32 * ratio) + "," + (54 + 175 * ratio) + "," + (77 + 102 * ratio) + ")"
        : gradient;
    c.fill(reg.path);
    c.strokeStyle = q ? "#a4ffeb" : "#4ab1c8aa";
    c.lineWidth = q ? 1.7 : 0.8;
    c.stroke(reg.path);
  }
  c.save();
  c.clip(outline);
  c.fillStyle = "#76d9ed29";
  for (let x = 0; x < w; x += 5) for (let y = 0; y < h; y += 5) c.fillRect(x, y, 1, 1);
  c.restore();
  points = stations.map((s) => xy(project([s.lon, s.lat])));
  if (!heat) {
    c.globalCompositeOperation = "lighter";
    const r = Math.max(1.5, Math.min(4, w / 218));
    const glow = document.createElement("canvas");
    glow.width = glow.height = 32;
    const ctx = glow.getContext("2d"),
      g = ctx.createRadialGradient(16, 16, 0, 16, 16, 16);
    g.addColorStop(0, "#5effda");
    g.addColorStop(0.18, "#26f5c7a1");
    g.addColorStop(0.45, "#00e7ae20");
    g.addColorStop(1, "#00e5bd00");
    ctx.fillStyle = g;
    ctx.fillRect(0, 0, 32, 32);
    for (const [x, y] of points) c.drawImage(glow, x - r, y - r, r * 2, r * 2);
  }
  c.restore();
  const sw = Math.min(w * 0.105, h * 0.125),
    sh = sw * 1.4,
    sx = w - sw - 18,
    sy = h - sh - 18;
  c.save();
  c.translate(sx, sy);
  c.fillStyle = "#091b2bdf";
  c.strokeStyle = "#355568";
  c.fillRect(0, 0, sw, sh);
  c.strokeRect(0, 0, sw, sh);
  c.beginPath();
  c.rect(0, 0, sw, sh);
  c.clip();
  c.strokeStyle = "#5793a5";
  c.fillStyle = "#16556a";
  c.lineWidth = 0.85;
  for (const reg of regions)
    for (const line of reg.lines) {
      if (line[0][1] > 25 && reg.key !== 44) continue;
      c.beginPath();
      line.forEach(([x, y], i) => {
        const u = ((x - 105) * sw) / 20,
          v = ((23 - y) * sh) / 22;
        if (i) c.lineTo(u, v);
        else c.moveTo(u, v);
      });
      c.fill();
      c.stroke();
    }
  c.fillStyle = "#90b2c4";
  c.font = Math.max(9, sw * 0.16) + "px sans-serif";
  c.fillText("南海", 4, sh - 5);
  c.restore();
}
let bounds = { l: 1e6, r: -1e6, t: 1e6, b: -1e6 };
// 从行政区代码取得省级编号，将 GeoJSON 外环与站点省级目录关联。
export function drawMap(geo, list) {
  stations = list;
  grouped = !geo;
  if (grouped) {
    document.querySelector(".region h2").textContent = "省份分组 · 示意图";
    $("map").setAttribute("aria-label", "按省份分组的模拟换电站，点选查看统计");
  }
  regions = grouped ? groupStations(list) : geo.features.map((f) => {
    const key = Number(f.properties.adcode) / 10000;
    const lines = (f.geometry.type === "Polygon" ? [f.geometry.coordinates] : f.geometry.coordinates).map(
      (p) => p[0],
    );
    for (const l of lines)
      for (const v of l)
        if (v[1] >= 17.4) {
          const [x, y] = project(v);
          bounds.l = Math.min(bounds.l, x);
          bounds.r = Math.max(bounds.r, x);
          bounds.b = Math.max(bounds.b, y);
          bounds.t = Math.min(bounds.t, y);
        }
    return { key, name: list.find((s) => s.region === key)?.province, lines };
  });
  draw();
  new ResizeObserver(draw).observe($("geo"));
  requestAnimationFrame(animate);
}
// 最多显示最近 12 笔的脉冲。绘制多少次都不会改变换电总数。
function animate(now) {
  requestAnimationFrame(animate);
  if (now - last < 32 || !frame) return;
  last = now;
  fx.clearRect(0, 0, w, h);
  if (heat) return;
  let used = [];
  for (let i = 0; i < Math.min(12, frame.recent.length); i++) {
    const e = frame.recent[i],
      s = stations[e.stationId - 1],
      [x, y] = points[s.id - 1];
    if (x < 0 || y < 0 || x > w || y > h) continue;
    const p = frame.speed ? (now / 2200 + i * 0.31) % 1 : 0.55;
    fx.beginPath();
    fx.arc(x, y, 4 + p * 19, 0, 2 * pi);
    fx.fillStyle = "rgba(26,255,195," + 0.25 * (1 - p) + ")";
    fx.fill();
    fx.strokeStyle = "rgba(67,255,215," + (1 - p) + ")";
    fx.lineWidth = 1.25;
    fx.stroke();
    fx.fillStyle = "#fcfffe";
    fx.beginPath();
    fx.arc(x, y, 2.6, 0, 7);
    fx.fill();
    if (
      !grouped && used.length < (w > 460 ? 3 : 2) &&
      !used.some((a) => Math.abs(x - a[0]) < 97 && Math.abs(y - a[1]) < 80) &&
      y > 100 &&
      x < w - 50 &&
      x > 44
    )
      used.push([x, y, s.city]);
  }
  for (const [x, y, name] of used) {
    const size = Math.max(11, Math.min(17, w / 53));
    fx.font = "550 " + size + 'px "PingFang SC",sans-serif';
    fx.textAlign = "center";
    const width = fx.measureText(name + " +1").width + 22,
      by = y - size * 4.25;
    fx.beginPath();
    fx.moveTo(x, y - 4);
    fx.lineTo(x, by + size * 2.1);
    fx.strokeStyle = "#60eacc";
    fx.lineWidth = 1;
    fx.stroke();
    fx.fillStyle = "#08222df5";
    fx.strokeStyle = "#45bfab";
    fx.beginPath();
    fx.roundRect(x - width / 2, by, width, size * 2.1, 5);
    fx.fill();
    fx.stroke();
    fx.fillStyle = "#f6ffff";
    fx.fillText(name, x - size * 0.7, by + size * 1.42);
    fx.fillStyle = "#4dffd1";
    fx.fillText("+1", x + width / 2 - size * 1.38, by + size * 1.42);
  }
}
// 流水详情跟随选中的那一笔，省份和城市汇总则随新快照更新。
function info() {
  $("info").hidden = !focus;
  if (!focus) return;
  const a = focus;
  $("where").textContent = a.title;
  const rank = a.city
    ? frame.cities.find((r) => r.name === a.city)
    : frame.regions.find((r) => r.name === a.name);
  const lines = a.swap
    ? [
        ["站点编号", "S" + String(a.swap.stationId).padStart(5, "0")],
        ["换电用时", a.swap.seconds + " 秒"],
        ["完成时间", new Date((a.swap.at + 28800) * 1000).toISOString().slice(11, 19)],
        ["上报方式", a.swap.replayed ? "离线补传" : "实时上报"],
      ]
    : rank
      ? [
          ["今日换电", rank.count.toLocaleString("en-US") + " 次"],
          ["在线站点", rank.online + " / " + rank.stations],
        ]
      : [["站点数量", "暂无模拟站点"]];
  $("detail").innerHTML = lines.map(([k, v]) => "<div>" + k + "<b>" + v + "</b></div>").join("");
}
// 地图点选、地区排行和流水点击共用这一个选择入口。
export function select(type, data) {
  if (type === "station") {
    const s = stations[data.stationId - 1];
    focus = { title: s.city + s.name, province: s.region, swap: data };
  } else if (type === "city") {
    const s = stations.find((s) => s.city === data);
    focus = { title: data, city: data, province: s.region };
  } else if (type === "province") {
    const s = regions.find((r) => r.name === data);
    focus = { title: data, name: data, province: s.key };
  } else focus = null;
  if (focus && innerWidth < 1051) $("geo").scrollIntoView({ block: "center", behavior: "smooth" });
  info();
  draw();
}
// 站点模式只刷新事件层。热力模式以今日换电量着色，需重新绘制省界内的填充。
export function updateMap(f) {
  frame = f;
  if (heat) draw();
  info();
}
$("closeInfo").onclick = () => select();
const layers = [...$("layers").children];
layers.forEach(
  (b, i) =>
    (b.onclick = () => {
      heat = i === 1;
      layers.forEach((x) => x.setAttribute("aria-pressed", x === b));
      $("keys").hidden = heat;
      $("heatKey").hidden = !heat;
      draw();
    }),
);
function zoom(n) {
  const old = scale;
  scale = Math.max(1, Math.min(5, scale * n));
  const ratio = old === 1 ? 0 : (scale - 1) / (old - 1);
  dx *= ratio;
  dy *= ratio;
  draw();
}
$("in").onclick = () => zoom(1.4);
$("out").onclick = () => zoom(1 / 1.4);
$("reset").onclick = () => {
  scale = 1;
  dx = dy = 0;
  select();
};
map.onpointerdown = (e) => {
  drag = { x: e.offsetX, y: e.offsetY, dx, dy };
  map.setPointerCapture(e.pointerId);
};
map.onpointermove = (e) => {
  if (!drag || scale === 1) return;
  const a = (w * (scale - 1)) / 2,
    b = (h * (scale - 1)) / 2;
  dx = Math.max(-a, Math.min(a, drag.dx + e.offsetX - drag.x));
  dy = Math.max(-b, Math.min(b, drag.dy + e.offsetY - drag.y));
  draw();
};
// 位移较小时视为点选。命中检测使用画布像素，需乘以渲染时的像素比。
map.onpointerup = (e) => {
  if (drag && Math.hypot(drag.x - e.offsetX, drag.y - e.offsetY) < 5) {
    const r = regions.find((p) => p.name && c.isPointInPath(p.path, e.offsetX * d, e.offsetY * d));
    if (r) select("province", r.name);
    else select();
  }
  drag = null;
};
map.onpointercancel = () => (drag = null);
