// Ostrich reports: bar chart of one tag's totals (or averages) per month, day or hour, with uPlot.
(function () {
  const charts = new Map();

  function bars(el, opts) {
    const old = charts.get(el);
    if (old) { old.destroy(); charts.delete(el); }
    el.innerHTML = "";
    if (!opts || !opts.labels || opts.labels.length === 0) return;
    const x = opts.labels.map((_, i) => i);
    const fmt = v => v == null ? "—" : Number(v).toLocaleString(undefined, { maximumFractionDigits: 2 });
    const width = Math.max(320, el.clientWidth || 800);
    const u = new uPlot({
      width, height: 260,
      legend: { show: true },
      cursor: { points: { show: false } },
      scales: { x: { time: false, range: [-0.6, x.length - 0.4] }, y: { range: (u, min, max) => [Math.min(0, min), max > 0 ? max * 1.08 : 1] } },
      axes: [
        { values: (u, ticks) => ticks.map(t => opts.labels[t] ?? ""), space: 40, gap: 4, size: 40 },
        { label: opts.unit || "", values: (u, ticks) => ticks.map(fmt), size: 70 },
      ],
      series: [
        { label: opts.xLabel || "", value: (u, v) => v == null ? "" : (opts.labels[v] ?? "") },
        {
          label: opts.title, stroke: "#1f6fb2", fill: "rgba(31,111,178,0.55)", width: 1,
          value: (u, v) => fmt(v) + (opts.unit ? " " + opts.unit : ""),
          paths: uPlot.paths.bars({ size: [0.7, 60] }), points: { show: false },
        },
        {
          label: "Edited", stroke: "#c2410c", fill: "rgba(194,65,12,0.7)", width: 1,
          value: (u, v) => v == null ? "" : "corrected",
          paths: uPlot.paths.bars({ size: [0.7, 60] }), points: { show: false },
        },
      ],
    }, [x, opts.values.map((v, i) => opts.edited[i] ? null : v), opts.values.map((v, i) => opts.edited[i] ? v : null)], el);
    charts.set(el, u);
  }

  function dispose(el) {
    const c = charts.get(el);
    if (c) { c.destroy(); charts.delete(el); }
  }

  window.ostrichReports = { bars, dispose };
})();
