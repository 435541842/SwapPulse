// Deterministic sample frame for the README. All values come from this fixture or the local station catalogue.
const fs = require("node:fs");

module.exports = function preview(sample) {
  const stations = JSON.parse(fs.readFileSync(".run/layout-9873.json", "utf8"));
  const now = Date.parse("2026-12-22T09:38:26+08:00") / 1000;
  const rank = (key) => {
    const groups = new Map();
    for (const s of stations) {
      const name = s[key];
      if (!groups.has(name)) groups.set(name, { name, count: 0, stations: 0, online: 0 });
      const row = groups.get(name);
      row.stations++;
      row.online++;
      row.count += 5 + (13 * s.id) % 23;
    }
    return [...groups.values()].sort((a,b) => b.count - a.count);
  };
  const regions = rank("province");
  const recent = Array.from({length: 20}, (_, i) => ({
    stationId: (843 + i * 1763) % stations.length + 1, sequence: 300-i,
    at: now - Math.floor(i / 3), seconds: 128 + 17 * i % 53, replayed: i === 5,
  }));
  const series = (base) => Array.from({length: 60}, (_, i) =>
    Math.round(base + 2*Math.sin(i/4) + 1.7*Math.cos(2*i/3) + 0.7*Math.sin(13*i)));
  const live = {current: series(7), previous: series(5), step: 1, end: now};
  return {
    ...sample, now, regions, cities: rank("city"), recent, speed: 1, busy: 1043,
    today: regions.reduce((total, row) => total+row.count, 0),
    lastMinute: live.current.reduce((a,b) => a+b), total: 12846795,
    live, meanSeconds: 153, ignored: 7, replays: 16,
  };
};
