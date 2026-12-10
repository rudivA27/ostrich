// Ostrich trend: draws logged values with uPlot. Stored values are joined with straight lines
// (swinging-door compression keeps every value within its deadband of these lines); step tags
// (booleans, states) hold their value until the next one. A value-less bad-quality marker (for
// example "no communication") breaks the line.
(function () {
  const palette = ["#1f77b4", "#d62728", "#2ca02c", "#ff7f0e", "#9467bd", "#8c564b", "#e377c2", "#17becf", "#7f7f7f", "#bcbd22"];
  const charts = new Map();

  function colour(i) { return palette[i % palette.length]; }

  function qualityName(q) {
    const c = q >>> 0;
    if ((c >>> 30) === 0) return "";
    return (c >>> 30) === 1 ? "uncertain" : "bad";
  }

  async function fetchData(opts, width) {
    const params = new URLSearchParams({
      tags: opts.tags.join(","),
      start: new Date(opts.start).toISOString(),
      end: new Date(opts.end).toISOString(),
      points: Math.max(400, Math.round(width * 1.5)),
    });
    const r = await fetch("api/history/trend?" + params, { credentials: "same-origin" });
    if (!r.ok) throw new Error(await r.text() || r.statusText);
    return r.json();
  }

  function build(series) {
    // Align every series on one time axis: undefined = no value at that time (skipped),
    // null = a stored "no value" (drawn as a gap).
    const xs = new Set();
    for (const s of series) for (const p of s.points) xs.add(p.t);
    const x = Array.from(xs).sort((a, b) => a - b);
    const index = new Map(x.map((t, i) => [t, i]));
    const data = [x.map(t => t / 1000)];
    const quality = [];
    for (const s of series) {
      const ys = new Array(x.length).fill(undefined);
      const qs = new Array(x.length).fill(undefined);
      for (const p of s.points) {
        const i = index.get(p.t);
        ys[i] = p.v === null || p.v === undefined ? null : p.v;
        qs[i] = p.q;
      }
      data.push(ys);
      quality.push(qs);
    }
    return { data, quality };
  }

  function axesFor(series) {
    // One y scale per unit; the first two units get an axis (left and right).
    const units = [];
    for (const s of series) {
      const u = s.dataType === "bool" ? "bool" : (s.unit || "");
      if (!units.includes(u)) units.push(u);
    }
    return units;
  }

  function render(el, series, opts) {
    const old = charts.get(el);
    if (old) { old.destroy(); charts.delete(el); }
    el.innerHTML = "";
    const numeric = series.filter(s => s.dataType !== "string");
    if (numeric.length === 0) {
      el.innerHTML = '<p class="muted" style="padding:16px">Choose one or more tags to trend.</p>';
      return;
    }
    const { data, quality } = build(numeric);
    const units = axesFor(numeric);
    const scales = { x: { time: true, min: opts.start / 1000, max: opts.end / 1000 } };
    units.forEach(u => { scales["u:" + u] = u === "bool" ? { range: [-0.1, 1.1] } : { auto: true }; });

    const uSeries = [{ label: "Time", value: (u, v) => v == null ? "" : new Date(v * 1000).toLocaleString() }];
    numeric.forEach((s, i) => {
      const unit = s.dataType === "bool" ? "bool" : (s.unit || "");
      uSeries.push({
        label: s.name + (s.unit ? " (" + s.unit + ")" : "") + (s.decimated ? " ≈" : ""),
        scale: "u:" + unit,
        stroke: colour(opts.colours ? opts.colours[s.tagId] ?? i : i),
        width: 1.5,
        spanGaps: false,
        paths: s.step ? uPlot.paths.stepped({ align: 1 }) : uPlot.paths.linear(),
        points: { show: (u, si) => data[0].length < 300, size: 4 },
        value: (u, v, si, di) => {
          if (di == null) return "—";
          if (v === null) {
            const q = quality[si - 1][di];
            return q === undefined ? "" : "no value (" + (q >>> 0).toString(16).toUpperCase().padStart(8, "0") + ")";
          }
          if (v === undefined) return "";
          const q = quality[si - 1][di];
          const qn = q === undefined ? "" : qualityName(q);
          const txt = s.dataType === "bool" ? (v ? "true" : "false") : (Math.abs(v) >= 1000 ? v.toFixed(1) : +v.toPrecision(6));
          return qn ? txt + " (" + qn + ")" : txt;
        },
      });
    });

    const axes = [{ stroke: "#5d6878", grid: { stroke: "#eef0f4" } }];
    units.slice(0, 2).forEach((u, i) => axes.push({
      scale: "u:" + u,
      side: i === 0 ? 3 : 1,
      label: u === "bool" ? "" : u,
      stroke: "#5d6878",
      grid: { show: i === 0, stroke: "#eef0f4" },
      size: 60,
      values: u === "bool" ? (self, ticks) => ticks.map(t => t === 0 ? "false" : t === 1 ? "true" : "") : undefined,
    }));

    const chart = new uPlot({
      width: Math.max(300, el.clientWidth - 4),
      height: opts.height || 440,
      scales,
      series: uSeries,
      axes,
      cursor: { drag: { x: true, y: false } },
      legend: { live: true },
      hooks: {
        setSelect: [u => {
          if (u.select.width < 5) return;
          const min = u.posToVal(u.select.left, "x"), max = u.posToVal(u.select.left + u.select.width, "x");
          u.setSelect({ width: 0, height: 0 }, false);
          if (opts.dotnet) opts.dotnet.invokeMethodAsync("Zoom", min * 1000, max * 1000);
        }],
      },
    }, data, el);
    charts.set(el, chart);
  }

  window.ostrichTrend = {
    async show(el, opts) {
      try {
        const series = await fetchData(opts, el.clientWidth);
        render(el, series, opts);
        return series.map(s => ({ tagId: s.tagId, points: s.points.length, decimated: s.decimated }));
      } catch (e) {
        el.innerHTML = '<div class="alert error">' + (e.message || e) + "</div>";
        return [];
      }
    },
    resize(el) {
      const c = charts.get(el);
      if (c) c.setSize({ width: Math.max(300, el.clientWidth - 4), height: c.height });
    },
    dispose(el) {
      const c = charts.get(el);
      if (c) { c.destroy(); charts.delete(el); }
    },
  };
  window.addEventListener("resize", () => { for (const el of charts.keys()) window.ostrichTrend.resize(el); });
})();
