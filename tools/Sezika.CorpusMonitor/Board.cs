using System.Globalization;

internal static class Board
{
    internal static string Render(TrainingStatus? s, HostTelemetrySample? host, int? points)
    {
        var width = points is 30 or 120 ? points.Value : 60;
        const string title = "福海服务区 · Sezika v5 全量训练";
        var body = s is null
            ? "<h1>训练进度暂不可用</h1><p>等待已核验的 v5 进度，页面将在 15 秒后重新读取。</p>"
            : Overview(s, host, width);
        return $$$"""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="refresh" content="15"><title>{{{title}}}</title><style>{{{Style}}}</style></head>
            <body><div class="wrap"><header><div class="brand"><i></i>Sezika <em>v5</em></div>
            <div>福海服务区 <b>/</b> 训练监控</div></header><main>{{{body}}}</main>
            <footer>北京时间 UTC+8　·　每 15 秒刷新　·　只读监测</footer></div></body></html>
            """;
    }

    private static string Overview(TrainingStatus s, HostTelemetrySample? h, int width)
    {
        var (state, tone) = s.State switch
        {
            "training" => ("训练中", "live"), "starting" => ("正在恢复", "live"),
            "saving" => ("保存断点", "live"), "verifying" => ("独立校验", "live"),
            "evaluating" => ("开发评测", "live"), "complete" => ("已完成验证", "live"),
            "stopped" => ("已停止", "warn"), "failed" => ("异常退出", "warn"),
            "stalled" => ("超过两分钟未见新步数", "warn"),
            "stale" => ("数据已过期", "warn"), _ => ("等待数据", "warn")
        };
        var percent = 100d * s.Updates / s.Global;
        var stagePercent = 100d * (s.Updates - s.StageStart) / Math.Max(1, s.StageEnd - s.StageStart);
        var date = s.UpdatedUtc.ToOffset(TimeSpan.FromHours(8));
        var rate = s.Rate is > 0 ? s.Rate : null;
        var remain = rate.HasValue ? (s.Global - s.Updates) / rate.Value / 86400 : double.NaN;
        string eta = double.IsFinite(remain) && remain is >= 0 and < 365
            ? remain >= 1 ? $"约 {remain:F1} 天" : $"约 {remain * 24:F1} 小时" : "—";
        string etaNote = double.IsFinite(remain) && remain is >= 0 and < 365
            ? $"按近窗速度推算至 {date.AddDays(remain):MM-dd HH:mm}" : "等待连续训练样本";
        string health = s.State is "stale" or "stopped" or "failed" ? "—" :
            s.HealthMs is { } ms ? $"{ms:N0} ms" : "未取得";
        string Value(double? n, string unit) => n is null ? "—" : $"{n:F0}{unit}";
        var usage = h?.VramUsedMiB is { } used && h.VramTotalMiB is > 0 ? $"{used / 1024d:F1} / {h.VramTotalMiB / 1024d:F1} GiB" : "—";
        var loss = s.Loss is { } n ? $"{n:F4}" : "—";
        var tokens = s.Tokens is { } t ? $"{t:N0}" : "—";
        return $$$"""
            <div class="line"><h1>全量训练进度</h1><div class="status"><span class="{{{tone}}}">{{{state}}}</span><time>{{{date:MM-dd HH:mm:ss}}} 更新</time></div></div>
            <section class="hero">
              <div class="context">17 个来源　/　FP32 全参数训练　/　每批 8 条</div>
              <div class="numbers"><div><strong>{{{s.Updates:N0}}}</strong> <small>/ {{{s.Global:N0}}} 步</small></div><div class="pct">{{{percent:F3}}}%</div></div>
              <progress aria-label="整轮更新进度" max="{{{s.Global}}}" value="{{{s.Updates}}}"></progress>
              <div class="numbers sub"><div>已读取 {{{s.Records:N0}}} / {{{s.TotalRecords:N0}}} 条原始记录</div><div>第 1 轮，共 1 轮</div></div>
              <div class="kpis">
                <div>当前阶段 <strong>{{{s.Attempt:D2}}} <small>· {{{stagePercent:F1}}}%</small></strong><small>{{{s.StageStart:N0}}} → {{{s.StageEnd:N0}}} 步</small></div>
                <div>近期速度<strong>{{{(rate is null ? "—" : $"{rate:F2}")}}} <small>步/秒</small></strong><small>{{{(rate is null ? "等待采样" : $"{rate * 8:F2} 条记录/秒")}}}</small></div>
                <div>预计剩余<strong>{{{eta}}}</strong><small>{{{etaNote}}}</small></div>
                <div>已保存 / 阶段已验<strong>{{{s.Saved:N0}}} <small>/</small> {{{s.Verified:N0}}}</strong><small>每 1,024 步定期保存</small></div>
              </div>
            </section>
            <div class="grid">
              <section><div class="line"><h2>批次损失</h2>
              <nav aria-label="显示最近样本数">{{{Option(30,width)}}}{{{Option(60,width)}}}{{{Option(120,width)}}}</nav></div>
              <div class="current"><strong>{{{loss}}}</strong> <small>最近一批　{{{tokens}}} tokens</small></div>
              {{{Chart(s.Recent, width)}}}
              <div class="caption">每 10 步采样，批次来源和长度会变化。损失不代表正确率。</div></section>
              <section><div class="line"><h2>设备与业务</h2><small>RTX 4090</small></div>
              <dl><dt>GPU 利用率</dt><dd>{{{Value(h?.GpuPercent,"%")}}}</dd><dt>GPU 温度</dt><dd>{{{Value(h?.GpuTemperatureC," ℃")}}}</dd>
              <dt>整卡显存</dt><dd>{{{usage}}}</dd><dt>CPU / 内存</dt><dd>{{{Value(h?.CpuPercent,"%")}}} / {{{Value(h?.RamPercent,"%")}}}</dd>
              <dt>训练盘可用</dt><dd>{{{(s.FreeGiB is null ? "—" : $"{s.FreeGiB} GiB")}}}</dd>
              <dt>业务健康探测</dt><dd>{{{health}}}</dd></dl></section>
            </div>
            {{{Evaluation(s.Development)}}}
            """;
    }

    private static string Option(int value, int selected) =>
        $"<a href=\"?points={value}\" aria-current=\"{(value == selected ? "true" : "false")}\">近 {value} 点</a>";

    private static string Chart(Sample[] samples, int count)
    {
        var rows = samples.TakeLast(count).ToArray();
        if (rows.Length < 2) return "<p>正在收集本阶段的损失样本</p>";
        var high = Math.Max(0.0001, rows.Max(x => x.Loss));
        double range = Math.Max(1, rows[^1].Update - rows[0].Update);
        var path = string.Join(' ', rows.Select(x => FormattableString.Invariant(
            $"{(x.Update - rows[0].Update) * 720 / range:F2},{140 - x.Loss / high * 134:F2}")));
        return $$$"""
            <div class="chart"><small>{{{high:F3}}}</small>
            <svg viewBox="0 0 720 142" preserveAspectRatio="none" role="img" aria-label="近 {{{rows.Length}}} 个采样点的训练损失">
            <defs><linearGradient id="wash" x2="0" y2="1"><stop stop-color="#11a982" stop-opacity=".28"/><stop offset="1" stop-color="#11a982" stop-opacity=".02"/></linearGradient></defs>
            <path d="M0 6H720 M0 73H720 M0 140H720" stroke="#d8e5df" stroke-dasharray="5 4"/>
            <polygon points="0,140 {{{path}}} 720,140" fill="url(#wash)"/>
            <polyline points="{{{path}}}" stroke="#087d67" stroke-width="2" stroke-linejoin="round" vector-effect="non-scaling-stroke" fill="none"/>
            </svg></div>
            <div class="line scale"><span>第 {{{rows[0].Update:N0}}} 步</span><span>第 {{{rows[^1].Update:N0}}} 步</span></div>
            """;
    }

    private static string Evaluation(Quality? q) => q == null
        ? "<section><h2>独立开发评测</h2><p>暂无可核验的报告。</p></section>"
        : $$$"""
        <section class="dev"><div class="line"><h2>独立开发评测</h2><span>第 {{{q.Step:N0}}} 步</span></div>
        <div class="quality">
        <div>最大目标项命中<strong>{{{q.Hits}}} / 544</strong></div><div>换序后改选<strong>{{{q.RotationChanges}}} / 321</strong></div>
        <div>布尔正例命中<strong>{{{q.PositiveHits}}} / 41</strong></div><div>布尔负例命中<strong>{{{q.NegativeHits}}} / 102</strong></div>
        <div>SNLI 六排列命中<strong>{{{q.SnliHits}}} / 192</strong></div>
        <div>六次固定选位<strong>{{{q.FixedPosition}}} / 32</strong></div><div>六次同错<strong>{{{q.StableWrong}}} / 32</strong></div>
        <div>预测为矛盾<strong>{{{q.ContradictionVotes}}} / 192</strong></div></div>
        <div class="caption">17 个来源各 32 题，含软标签。来源等权交叉熵 {{{q.CrossEntropy:F4}}}，均匀预测基线 1.4732。开发评测不作上线验收。</div></section>
        """;

    private const string Style = """
    :root{color-scheme:light;--ink:#112f31;--muted:#546b6a;--edge:#dce5e1;--jade:#06705e}
    *{box-sizing:border-box}body{margin:0;background:#f3f6f3;color:var(--ink);font:15px/1.5 "Segoe UI","PingFang SC","Microsoft YaHei",sans-serif;font-variant-numeric:tabular-nums}
    .wrap{max-width:1160px;margin:auto;padding:0 36px 32px}header,.line,.numbers,.status,.brand{display:flex;align-items:center;justify-content:space-between;gap:14px}
    header{height:74px;border-bottom:1px solid #d2ded8;color:var(--muted);font-size:14px}.brand{font:bold 24px/1 "Trebuchet MS",sans-serif;letter-spacing:-1px;color:var(--ink);gap:9px}
    i{display:block;width:23px;height:25px;transform:skew(-26deg);background:linear-gradient(90deg,#096657 28%,transparent 28% 38%,#0e8870 38% 66%,transparent 66% 76%,#32b693 76%)}
    em{font:600 13px/1.6 monospace;border:1px solid #aac7ba;color:var(--jade);padding:0 6px;border-radius:5px;letter-spacing:0}b{color:#99afa7;padding:0 6px}
    h1,h2,dl,dd{margin:0}h1{font-size:29px;letter-spacing:-.8px}h2{font-size:18px}
    main>.line{margin:24px 0 17px}.status{font-size:13px;color:var(--muted)}.status span{display:flex;align-items:center;gap:7px;font-weight:600}
    .live{color:#056b51}.warn{color:#ac4d10}.status span:before{content:"";width:8px;height:8px;background:currentColor;border-radius:50%}
    section{background:white;border:1px solid var(--edge);border-radius:16px;padding:23px 26px}
    .hero{background:radial-gradient(ellipse at top right,#15564d,transparent 67%),#103838;color:white;padding:28px 32px;border:none;position:relative;overflow:hidden}
    .hero:before{content:"";position:absolute;right:-9%;top:-380px;width:640px;height:640px;border-radius:50%;background:repeating-radial-gradient(ellipse at center,transparent 0 15px,#c5f7ce12 16px 17px);transform:skewX(-25deg);pointer-events:none}
    .hero>*{position:relative}.context,.sub,.hero small,.kpis{color:#c0d8d3;font-size:14px}
    .numbers{align-items:baseline}.numbers strong{font-size:clamp(41px,5vw,64px);letter-spacing:-2px;font-weight:600}.numbers small{font-size:20px}
    .pct{font-size:32px;color:#a9f5ba;font-weight:600}
    progress{display:block;width:100%;height:9px;appearance:none;border:none;border-radius:6px;overflow:hidden;background:#ffffff30;margin:5px 0 10px}
    progress::-webkit-progress-bar{background:transparent}progress::-webkit-progress-value{background:#acfac1}progress::-moz-progress-bar{background:#acfac1}
    .kpis,.quality{display:grid;grid-template-columns:repeat(4,1fr);gap:16px;border-top:1px solid #ffffff30;margin-top:23px;padding-top:20px}
    .kpis strong,.quality strong{display:block;font-size:24px;color:white;font-weight:600;line-height:1.65}
    .kpis strong small{font-size:16px}.kpis small{font-size:13px}.grid{display:grid;grid-template-columns:1.75fr 1fr;gap:16px;margin:16px 0}
    nav{display:flex;background:#eff4f1;border-radius:7px;padding:3px}a{color:var(--muted);text-decoration:none;padding:4px 9px;font-size:12px;border-radius:5px}
    a[aria-current=true]{color:#076c52;background:white;box-shadow:0 1px 3px #192b2522;font-weight:bold}a:hover{color:#053d32}
    .current{margin:10px 0 4px}.current strong{font-size:29px;margin-right:10px;font-weight:600}
    .chart svg{width:100%;height:135px;display:block}.chart small,.scale{color:#607671;font-size:12px}
    dl{display:grid;grid-template-columns:auto auto;line-height:2.65;margin-top:14px}dt,small,.caption,.quality,footer{color:var(--muted)}
    dt,dd{border-top:1px solid #ecf0ed}dd{text-align:right;font-weight:600}.caption{font-size:13px;margin-top:12px}
    .quality{border-color:var(--edge);margin:15px 0;font-size:14px}.quality strong{color:var(--ink);font-size:20px}.dev span{font-size:14px;color:var(--jade)}
    footer{text-align:center;margin-top:22px;font-size:13px}main section{min-width:0}
    @media(max-width:880px){.grid{grid-template-columns:1fr}.kpis,.quality{grid-template-columns:1fr 1fr}.wrap{padding:0 20px 20px}.kpis strong{font-size:21px}}
    @media(max-width:580px){header{height:60px;font-size:12px}.brand{font-size:21px}.wrap{padding:0 12px 16px}.hero,section{padding:18px 15px;border-radius:12px}
    main>.line{align-items:start;flex-direction:column;gap:6px;margin:16px 2px}h1{font-size:24px}h2{font-size:16px}.status{width:100%}
    .context,.sub,.kpis,.kpis small,.quality{font-size:12px}.numbers small{font-size:14px}.numbers strong{font-size:31px;letter-spacing:-1px}.pct{font-size:20px}
    .numbers{gap:3px;flex-wrap:wrap;margin-top:8px}.sub{gap:3px 10px}.kpis,.quality{gap:14px 8px}.kpis strong,.quality strong{font-size:18px}.kpis strong small{font-size:13px}
    .grid{gap:12px;margin:12px 0}.line{gap:7px;flex-wrap:wrap}a{padding:4px 6px}.current strong{font-size:24px}dl{font-size:14px}}
    """;
}
