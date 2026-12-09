const el = id => document.getElementById(id);
const number = new Intl.NumberFormat('zh-CN');
const decimal = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 2 });
const percent = new Intl.NumberFormat('zh-CN', { style: 'percent', maximumFractionDigits: 4 });
const clock = new Intl.DateTimeFormat('zh-CN', {
  timeZone: 'Asia/Shanghai', month: '2-digit', day: '2-digit',
  hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23'
});
const shortClock = new Intl.DateTimeFormat('zh-CN', {
  timeZone: 'Asia/Shanghai', hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
});
const calendar = new Intl.DateTimeFormat('zh-CN', {
  timeZone: 'Asia/Shanghai', year: 'numeric', month: 'short', day: 'numeric',
  hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
});
const states = {
  preparing: '准备中', starting: '正在启动训练', training: '训练中', resuming: '正在接续下一阶段',
  validating: '独立验证', verifying: '校验阶段断点', complete: '全量训练完成', 'stage-complete': '当前阶段已完成',
  partial: '暂停 · 保留断点', cancelled: '训练已停止', failed: '训练异常退出',
  timeout: '达到阶段时限', stale: '更新暂不可用'
};
const rateStates = {
  collecting: '正在收集有效进度样本', stale: '近期进度已过期',
  stalled: '近两分钟未观测到步数增长', paused: '训练暂停',
  complete: '全量训练已完成', validating: '正在独立验证',
  verifying: '正在校验阶段断点', resuming: '正在接续下一阶段'
};
const rateSources = { observed: '看板进度', 'trainer-log': '训练日志' };
const services = {
  paused: '训练期间部分业务服务暂停', restoring: '正在恢复业务服务',
  restored: '业务服务健康检查通过', started: '业务服务已启动，部分健康检查待确认',
  needs_readback: '业务服务状态待复核'
};
const datasets = {
  resources: [
    { key: 'gpuPercent', label: 'GPU 使用率', color: '#d8f46b' },
    { key: 'vramPercent', label: '显存占用率', color: '#82caff', dash: [7, 4] },
    { key: 'cpuPercent', label: 'CPU 占用率', color: '#ffc075', dash: [4, 3] },
    { key: 'ramPercent', label: '内存使用率', color: '#d2a4fa', dash: [2, 4] }
  ],
  temperatures: [
    { key: 'gpuTemperatureC', label: 'GPU 温度', color: '#d8f46b' },
    { key: 'cpuTemperatureC', label: 'CPU 温度', color: '#ffc075', dash: [4, 3] },
    { key: 'chassisTemperatureC', label: '机箱温度', color: '#82caff', dash: [7, 4] }
  ],
  progress: [
    { key: 'updates', label: '已完成更新', color: '#d8f46b' },
    { key: 'saved', label: '已落盘', color: '#82caff', dash: [7, 4], step: true },
    { key: 'verified', label: '已校验', color: '#f5b765', dash: [2, 4], step: true }
  ],
  loss: [{ key: 'loss', label: 'Loss', color: '#eeaa9d' }]
};
const maximumSamples = 21600;
const charts = Object.entries(datasets).map(([name, series]) => ({
  name, series, canvas: el(name + '-chart'), readout: el(name + '-readout'),
  background: document.createElement('canvas'), selectedAt: null, values: []
}));
const range = el('range');
const lifecycle = new AbortController();
let currentRequest;
let timer;
let requestedMinutes = Number(range.value);
let latest;
let telemetry;
let trainingHistory;
let historyError = { resources: false, training: false };
let lastHistoryRequest = 0;

function duration(seconds) {
  if (!Number.isFinite(seconds) || seconds < 0) return '—';
  const minutes = Math.floor(seconds / 60);
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor(minutes % 1440 / 60);
  const remainder = minutes % 60;
  if (days) return number.format(days) + ' 天 ' + hours + ' 小时';
  if (hours) return hours + ' 小时 ' + remainder + ' 分';
  if (minutes) return minutes + ' 分';
  return Math.floor(seconds) + ' 秒';
}

function perRecord(seconds) {
  if (!Number.isFinite(seconds) || seconds <= 0) return '—';
  return decimal.format(seconds) + ' 秒/条';
}

function displayPercent(value) {
  return Number.isFinite(value) ? decimal.format(value) + '%' : '—';
}

function displayTemperature(value) {
  return Number.isFinite(value) ? decimal.format(value) + ' °C' : '传感器未提供读数';
}

function capacity(used, total) {
  if (!Number.isFinite(used) || !Number.isFinite(total)) return '';
  return decimal.format(used / 1024) + ' / ' + decimal.format(total / 1024) + ' GiB';
}

function axisNumber(value) {
  return Math.abs(value) >= 10000 ? decimal.format(value / 10000) + ' 万' : number.format(value);
}

function timedSamples(data, start, end) {
  return (data?.samples ?? []).slice(-maximumSamples).map(sample => ({
    ...sample, time: Date.parse(sample.atUtc)
  })).filter(sample => sample.time >= start && sample.time <= end);
}

function numberAxis(kind, values, series) {
  if (kind === 'resources') return [0, 25, 50, 75, 100];
  let max = 0;
  let min = Infinity;
  for (const point of values) {
    for (const { key } of series) {
      if (!Number.isFinite(point[key])) continue;
      max = Math.max(max, point[key]);
      min = Math.min(min, point[key]);
    }
  }
  if (kind === 'loss' || !Number.isFinite(min)) min = 0;
  const rough = Math.max((max - min) / 4, kind === 'loss' ? 0.25 : kind === 'temperatures' ? 2 : 1);
  const magnitude = 10 ** Math.floor(Math.log10(rough));
  const step = ([1, 2, 2.5, 5, 10].find(factor => factor * magnitude >= rough) ?? 10) * magnitude;
  const lower = Math.max(0, Math.floor(min / step) * step);
  const count = Math.max(1, Math.min(6, Math.ceil((max - lower) / step)));
  return Array.from({ length: count + 1 }, (_, index) => lower + index * step);
}

function nearestIndex(values, target) {
  if (!values.length) return -1;
  let low = 0;
  let high = values.length - 1;
  for (let count = 0; count < 16 && low < high; count++) {
    const mid = (low + high) >> 1;
    if (values[mid].time < target) low = mid + 1;
    else high = mid;
  }
  if (low > 0 && target - values[low - 1].time < values[low].time - target) return low - 1;
  return low;
}

function drawChart(chart, start, end, values, intervalSeconds, error) {
  const { canvas, background, series, name } = chart;
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  if (width < 100 || height < 50) return;

  chart.values = name === 'loss' ? values.filter(point => Number.isFinite(point.loss)) : values;
  chart.start = start;
  chart.end = end;
  chart.gap = Math.max(name === 'loss' ? 60 : 30, intervalSeconds * 3) * 1000;
  chart.error = error;
  const ticks = numberAxis(name, chart.values, series);
  const lower = ticks[0];
  const upper = ticks.at(-1);
  const margin = { left: width < 480 ? 51 : 64, top: 9, right: 13, bottom: 26 };
  const plotWidth = width - margin.left - margin.right;
  const plotHeight = height - margin.top - margin.bottom;
  chart.plot = { width: plotWidth, height: plotHeight, margin };
  const ratio = Math.min(window.devicePixelRatio || 1, 2);
  canvas.width = background.width = Math.floor(width * ratio);
  canvas.height = background.height = Math.floor(height * ratio);
  const ctx = background.getContext('2d');
  ctx.scale(ratio, ratio);
  const xAt = time => margin.left + (time - start) / (end - start) * plotWidth;
  const yAt = value => margin.top + (upper - value) / (upper - lower) * plotHeight;
  ctx.font = '11px "Atkinson Hyperlegible Next", "Microsoft YaHei", sans-serif';
  ctx.fillStyle = '#bcb8a6';
  ctx.strokeStyle = '#3e4037';
  ctx.textBaseline = 'middle';
  ctx.textAlign = 'right';
  for (const tick of ticks) {
    const y = yAt(tick);
    ctx.beginPath();
    ctx.moveTo(margin.left, y);
    ctx.lineTo(width - margin.right, y);
    ctx.stroke();
    const label = name === 'resources' ? displayPercent(tick) : name === 'progress' ? axisNumber(tick) :
      name === 'temperatures' ? displayTemperature(tick) : decimal.format(tick);
    ctx.fillText(label, margin.left - 7, y);
  }
  const timeDivisions = width < 480 ? 3 : 5;
  for (let index = 0; index <= timeDivisions; index++) {
    const x = margin.left + index / timeDivisions * plotWidth;
    ctx.beginPath();
    ctx.moveTo(x, margin.top);
    ctx.lineTo(x, height - margin.bottom);
    ctx.stroke();
    ctx.textAlign = index === 0 ? 'left' : index === timeDivisions ? 'right' : 'center';
    ctx.fillText(shortClock.format(start + index / timeDivisions * (end - start)), x, height - 11);
  }

  ctx.save();
  ctx.beginPath();
  ctx.rect(margin.left, margin.top - 2, plotWidth, plotHeight + 4);
  ctx.clip();
  for (const definition of series) {
    let previous = null;
    const dots = [];
    ctx.strokeStyle = definition.color;
    ctx.fillStyle = definition.color;
    ctx.lineWidth = 1.65;
    ctx.setLineDash(definition.dash ?? []);
    ctx.beginPath();
    for (const point of chart.values) {
      const value = point[definition.key];
      if (!Number.isFinite(value)) {
        previous = null;
        continue;
      }
      const x = xAt(point.time);
      const y = yAt(value);
      if (previous === null || point.time - previous.time > chart.gap) {
        ctx.moveTo(x, y);
        dots.push([x, y]);
      } else {
        if (definition.step) ctx.lineTo(x, previous.y);
        ctx.lineTo(x, y);
      }
      previous = { time: point.time, y };
    }
    ctx.stroke();
    for (const [x, y] of dots) {
      ctx.beginPath();
      ctx.arc(x, y, name === 'loss' ? 2.5 : 1.7, 0, Math.PI * 2);
      ctx.fill();
    }
  }
  ctx.restore();
  paintSelection(chart);
}

function sampleSummary(chart, point) {
  if (!point) return chart.error ? '采样接口暂不可用' : '所选时段暂无采样';
  const fields = chart.series.filter(({ key }) => Number.isFinite(point[key]));
  if (!fields.length) return clock.format(point.time) + ' · 该时刻暂无读数';
  const labels = fields.map(({ key, label }) => {
    const value = point[key];
    if (chart.name === 'resources') {
      const amount = key === 'vramPercent' ? capacity(point.vramUsedMiB, point.vramTotalMiB) :
        key === 'ramPercent' ? capacity(point.ramUsedMiB, point.ramTotalMiB) : '';
      return label + ' ' + displayPercent(value) + (amount ? '（' + amount + '）' : '');
    }
    if (chart.name === 'progress') return label + ' ' + number.format(value) + ' 步';
    if (chart.name === 'temperatures') return label + ' ' + displayTemperature(value);
    const update = Number.isFinite(point.lossUpdate) ? '（第 ' + number.format(point.lossUpdate) + ' 步）' : '';
    return 'Loss ' + value.toFixed(5) + update;
  });
  const origin = point.source === 'trainer-log' ? '（按训练日志推算）' : '';
  return clock.format(point.time) + origin + ' · ' + labels.join(' · ');
}

function paintSelection(chart) {
  const { canvas, background, plot, values, selectedAt, start, end } = chart;
  if (!plot) return;
  const ctx = canvas.getContext('2d');
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  ctx.drawImage(background, 0, 0);
  const point = selectedAt === null ? values.at(-1) : values[nearestIndex(values, selectedAt)];
  const visible = selectedAt === null || (point && Math.abs(point.time - selectedAt) <= chart.gap / 2);
  chart.readout.textContent = visible ? sampleSummary(chart, point) : '该时刻暂无采样';
  if (selectedAt === null || !visible || !point) return;
  const ratio = canvas.width / canvas.clientWidth;
  const x = ratio * (plot.margin.left + (point.time - start) / (end - start) * plot.width);
  ctx.strokeStyle = '#f2eee3a0';
  ctx.beginPath();
  ctx.moveTo(x, plot.margin.top * ratio);
  ctx.lineTo(x, (plot.margin.top + plot.height) * ratio);
  ctx.stroke();
}

function drawHistory() {
  const lastSample = Math.max(
    Date.parse(telemetry?.latestUtc) || 0,
    Date.parse(trainingHistory?.generatedUtc) || 0
  );
  const end = Math.max(Date.now(), lastSample);
  const start = end - requestedMinutes * 60000;
  const resources = timedSamples(telemetry, start, end);
  const training = timedSamples(trainingHistory, start, end);
  for (const chart of charts) {
    const isResources = chart.name === 'resources' || chart.name === 'temperatures';
    drawChart(chart, start, end, isResources ? resources : training,
      isResources ? telemetry?.sampleIntervalSeconds ?? 15 : trainingHistory?.samplePeriodSeconds ?? 10,
      isResources ? historyError.resources : historyError.training);
  }
  const current = resources.at(-1);
  const resourceFresh = current && end - current.time <= (telemetry?.sampleIntervalSeconds ?? 15) * 3000;
  const fresh = resourceFresh ? current : {};
  el('gpu').textContent = displayPercent(fresh.gpuPercent);
  el('vram').textContent = displayPercent(fresh.vramPercent);
  el('cpu').textContent = displayPercent(fresh.cpuPercent);
  el('ram').textContent = displayPercent(fresh.ramPercent);
  el('gpu-temperature').textContent = resourceFresh ? displayTemperature(fresh.gpuTemperatureC) : '暂无近期采样';
  el('cpu-temperature').textContent = resourceFresh ? displayTemperature(fresh.cpuTemperatureC) : '暂无近期采样';
  el('chassis-temperature').textContent = resourceFresh ? displayTemperature(fresh.chassisTemperatureC) : '暂无近期采样';
  el('vram-capacity').textContent = capacity(fresh.vramUsedMiB, fresh.vramTotalMiB);
  el('ram-capacity').textContent = capacity(fresh.ramUsedMiB, fresh.ramTotalMiB);
}

function renderStatus() {
  if (!latest) return;
  const status = latest;
  const time = new Date(status.updatedUtc);
  const stale = ['training', 'preparing', 'resuming', 'validating'].includes(status.state) &&
    Date.now() - time.getTime() > 45_000;
  const state = stale ? 'stale' : status.state;
  el('state').dataset.state = state;
  el('state').textContent = state === 'complete' && status.updates < status.global ?
    '已保存阶段断点' : (states[state] ?? state);
  el('clock').dateTime = status.updatedUtc;
  el('clock').textContent = clock.format(time) + ' 北京时间';
  el('step').textContent = number.format(status.updates);
  el('goal').textContent = number.format(status.global);
  el('bar').max = status.global;
  el('bar').value = status.updates;
  el('global').textContent = '已完成 ' + percent.format(status.updates / status.global) +
    (status.stageEnd && status.stageEnd < status.global ? ' · 当前阶段至 ' + number.format(status.stageEnd) + ' 步' : '');
  el('saved').textContent = number.format(status.saved);
  el('verified').textContent = Number.isFinite(status.verified) ? number.format(status.verified) : '—';
  el('loss').textContent = Number.isFinite(status.loss) ? status.loss.toFixed(5) : '—';
  el('tokens').textContent = Number.isFinite(status.tokens) ? number.format(status.tokens) + ' tokens' : '—';
  const recent = Array.isArray(status.recent) ? status.recent.filter(point =>
    Number.isFinite(point.update) && Number.isFinite(point.tokens) && Number.isFinite(point.loss)) : [];
  const sample = recent.at(-1);
  el('sample-detail').textContent = sample ?
    '最近采样 · 第 ' + number.format(sample.update) + ' 步 · ' + number.format(sample.tokens) +
      ' tokens · Loss ' + sample.loss.toFixed(5) +
      (Number.isFinite(sample.elapsedSeconds) ? ' · 日志累计 ' + duration(sample.elapsedSeconds) : '') :
    '当前状态没有可用的训练采样';
  const health = status.serviceReadback;
  const detail = health ? ' · Hearon ' + health.hearon + ' · Tomur ' + health.tomur +
    ' · 翻译 ' + health.translation + ' · ASR ' + health.asr : '';
  el('services').textContent = (services[status.services] ?? '') + detail;
}

function renderTiming() {
  const history = trainingHistory;
  const generated = Date.parse(history?.generatedUtc);
  const stale = !Number.isFinite(generated) || Date.now() - generated > 45_000;
  const hasRate = !stale && history.rateState === 'estimated' &&
    Number.isFinite(history.updatesPerSecond) && history.updatesPerSecond > 0;
  el('elapsed').textContent = duration(history?.elapsedSeconds);
  const started = Date.parse(history?.startedUtc);
  const finish = Date.parse(history?.estimatedCompletionUtc);
  const source = rateSources[history?.rateSource];
  const stage = stale ? '—' : duration(history.stageElapsedSeconds);
  el('elapsed-basis').textContent = Number.isFinite(started) ?
    '起于 ' + calendar.format(started) + ' · 含段间等待' +
      (stage === '—' ? '' : ' · 本段已运行 ' + stage) :
    '全量任务启动至今，含段间等待';
  const rateState = stale ? (historyError.training ? '训练时间接口暂不可用' : rateStates.collecting) :
    (rateStates[history.rateState] ?? rateStates.collecting);
  el('remaining').textContent = hasRate ? duration(history.remainingSeconds) :
    (!stale && ['complete', 'validating'].includes(history.rateState) ? '0 秒' : '—');
  el('eta').textContent = hasRate && Number.isFinite(finish) ?
    '预计完成训练于 ' + calendar.format(finish) :
    rateState;
  el('rate').textContent = hasRate ? decimal.format(history.updatesPerSecond) + ' 步/秒' : '—';
  el('rate-basis').textContent = hasRate ?
    '近 ' + duration(history.rateWindowSeconds) + ' 推进 ' +
    number.format(history.rateWindowUpdates) + ' 步' + (source ? ' · ' + source : '') : rateState;
  el('per-record').textContent = hasRate ? perRecord(1 / history.updatesPerSecond) : '—';
  el('per-record-basis').textContent = hasRate ?
    '按近窗平均速度估算 · ' + number.format(history.rateWindowUpdates) + ' 条样本' :
    '一条记录对应一次更新';
}

async function fetchJson(path, signal) {
  const response = await fetch(path, { cache: 'no-store', signal });
  if (!response.ok) throw new Error('Data unavailable');
  return response.json();
}

async function refresh(forceHistory = false) {
  if (lifecycle.signal.aborted) return;
  currentRequest?.abort();
  const request = new AbortController();
  currentRequest = request;
  clearTimeout(timer);
  const signal = AbortSignal.any([request.signal, lifecycle.signal, AbortSignal.timeout(6500)]);
  const minutes = requestedMinutes;
  const refreshHistory = forceHistory || Date.now() - lastHistoryRequest >= 15_000;
  const pending = [fetchJson('./status', signal)];
  if (refreshHistory) {
    lastHistoryRequest = Date.now();
    pending.push(fetchJson('./telemetry?minutes=' + minutes, signal));
    pending.push(fetchJson('./training-history?minutes=' + minutes, signal));
  }
  const [status, resources, training] = await Promise.allSettled(pending);
  if (request.signal.aborted || lifecycle.signal.aborted) return;
  try {
    if (status.status === 'fulfilled') {
      latest = status.value;
      renderStatus();
    } else {
      el('state').dataset.state = 'stale';
      el('state').textContent = states.stale;
    }
    if (refreshHistory) {
      if (resources.status === 'fulfilled') telemetry = resources.value;
      if (training.status === 'fulfilled') trainingHistory = training.value;
      historyError = { resources: resources.status === 'rejected', training: training.status === 'rejected' };
    }
    renderTiming();
    drawHistory();
  } finally {
    timer = setTimeout(refresh, 5000);
  }
}

for (const chart of charts) {
  const { canvas } = chart;
  const selectPointer = event => {
    if (!chart.plot) return;
    const relative = (event.clientX - canvas.getBoundingClientRect().left - chart.plot.margin.left) / chart.plot.width;
    chart.selectedAt = chart.start + Math.max(0, Math.min(1, relative)) * (chart.end - chart.start);
    paintSelection(chart);
  };
  canvas.addEventListener('pointermove', selectPointer);
  canvas.addEventListener('pointerdown', selectPointer);
  canvas.addEventListener('pointerleave', () => {
    chart.selectedAt = null;
    paintSelection(chart);
  });
  canvas.addEventListener('keydown', event => {
    if (!chart.values.length || !['ArrowLeft', 'ArrowRight', 'Home', 'End', 'Escape'].includes(event.key)) return;
    event.preventDefault();
    const index = chart.selectedAt === null ? chart.values.length - 1 : nearestIndex(chart.values, chart.selectedAt);
    const next = { ArrowLeft: index - 1, ArrowRight: index + 1, Home: 0, End: chart.values.length - 1 }[event.key];
    chart.selectedAt = event.key === 'Escape' ? null :
      chart.values[Math.max(0, Math.min(chart.values.length - 1, next))].time;
    paintSelection(chart);
  });
}
range.addEventListener('change', () => {
  requestedMinutes = Number(range.value);
  for (const chart of charts) chart.selectedAt = null;
  refresh(true);
});
const resize = new ResizeObserver(drawHistory);
for (const chart of charts) resize.observe(chart.canvas);
window.addEventListener('pagehide', event => {
  currentRequest?.abort();
  clearTimeout(timer);
  if (!event.persisted) {
    lifecycle.abort();
    resize.disconnect();
  }
});
window.addEventListener('pageshow', event => {
  if (event.persisted) refresh(true);
});
refresh();
