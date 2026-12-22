// 省份分组图只表示模拟站点和换电量。六边形的位置和面积没有地理含义。
const rows = [
  [65, 15, 23, 22],
  [62, 64, 11, 12, 21],
  [63, 61, 14, 13, 37, 32],
  [54, 51, 50, 41, 42, 34, 31],
  [53, 52, 43, 36, 33, 35],
  [45, 46, 44],
];

export function groupStations(stations) {
  return rows.flatMap((row, j) => row.map((key, i) => {
    const members = stations.filter((s) => s.region === key);
    return {
      key, name: members[0].province, members,
      col: i - (row.length - 1) / 2,
      row: j - (rows.length - 1) / 2,
    };
  }));
}

// 与地理底图共用点选路径、缩放、事件动画。按站号存位置，避免误把分组顺序当作站号。
export function drawTiles(c, regions, { w, h, scale, dx, dy, heat, focus, counts }) {
  const r = Math.max(1, Math.min((w - 30) / 12.5, (h - 110) / 9.8)) * scale;
  const max = Math.max(1, ...counts.map((a) => a.count));
  const points = [];
  c.save();
  c.textAlign = "center";
  c.textBaseline = "middle";
  for (const group of regions) {
    const x = w / 2 + dx + group.col * 1.75 * r;
    const y = h / 2 + dy + group.row * 1.52 * r + 5;
    const shape = group.path = new Path2D();
    for (let k = 0; k < 6; k++) {
      const theta = (k * Math.PI) / 3;
      shape.lineTo(x + 0.96 * r * Math.sin(theta), y + 0.96 * r * Math.cos(theta));
    }
    shape.closePath();
    const active = group.key === focus?.province;
    const value = counts.find((a) => a.name === group.name)?.count || 0;
    const ratio = Math.sqrt(value / max);
    c.fillStyle = active ? "#087d72" : heat
      ? "rgb(15," + (60 + 148 * ratio) + "," + (90 + 78 * ratio) + ")" : "#0a2c42";
    c.strokeStyle = active ? "#a6ffe1" : "#2d7594";
    c.lineWidth = active ? 2 : 1;
    c.fill(shape);
    c.stroke(shape);
    if (!heat) {
      const n = group.members.length;
      c.fillStyle = "#44f1c5b3";
      const size = Math.min(3, Math.max(0.8, r * 0.031));
      for (let i = 0; i < n; i++) {
        const a = i * 2.39996323;
        const radius = r * Math.sqrt(0.145 + 0.452 * (i + 0.5) / n);
        const sx = x + radius * Math.cos(a), sy = y + radius * Math.sin(a);
        points[group.members[i].id - 1] = [sx, sy];
        c.fillRect(sx - size / 2, sy - size / 2, size, size);
      }
    }
    c.fillStyle = heat && !active && ratio > 0.64 ? "#032a40" : "#e6f9ff";
    c.font = "600 " + Math.max(10, Math.min(20, r * 0.31)) + "px sans-serif";
    c.fillText(group.name, x, y - (heat ? r * 0.19 : 0));
    if (heat) {
      c.font = "600 " + Math.max(9, Math.min(17, r * 0.28)) + "px sans-serif";
      c.fillText(value.toLocaleString("en-US"), x, y + r * 0.23);
    }
  }
  c.restore();
  return points;
}
