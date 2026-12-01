using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace MyAPRS;

internal sealed class Dashboard
{
    private readonly HttpListener listener = new();

    internal async Task RunAsync(CancellationToken token)
    {
        listener.Prefixes.Add("http://+:5008/");
        listener.Start();
        using var registration = token.Register(() => listener.Close());
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext request;
            try { request = await listener.GetContextAsync(); }
            catch (HttpListenerException) when (token.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { break; }
            _ = Task.Run(() => HandleAsync(request), CancellationToken.None);
        }
    }

    private static bool TryRange(HttpListenerRequest request, out DateOnly from, out DateOnly through)
    {
        bool validFrom = DateOnly.TryParseExact(request.QueryString["from"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from);
        bool validThrough = DateOnly.TryParseExact(request.QueryString["through"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out through);
        return validFrom && validThrough && through >= from && through.DayNumber - from.DayNumber <= 366;
    }

    private static async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        try
        {
            string path = context.Request.Url?.AbsolutePath ?? "";
            if (context.Request.HttpMethod != "GET") { response.StatusCode = 405; return; }
            if (path == "/") await SendAsync(response, "text/html; charset=utf-8", Html);
            else if (path == "/api/status")
            {
                LoggerStatus? status = null;
                try
                {
                    using var file = Archive.OpenShared(Archive.StatusPath);
                    status = await JsonSerializer.DeserializeAsync<LoggerStatus>(file);
                    if (status is not null && DateTimeOffset.UtcNow - status.Updated > TimeSpan.FromSeconds(8)) status = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
                await SendAsync(response, "application/json", JsonSerializer.Serialize(new { callsign = Archive.Settings().Callsign, status }));
            }
            else if (path is "/api/histogram" or "/export")
            {
                if (!TryRange(context.Request, out var from, out var through))
                {
                    response.StatusCode = 400;
                    await SendAsync(response, "text/plain; charset=utf-8", "Choose a valid date range of at most 367 days.");
                    return;
                }
                string callsign = Archive.Settings().Callsign;
                if (path == "/api/histogram")
                {
                    await SendAsync(response, "application/json", JsonSerializer.Serialize(DailyCounts(callsign, from, through)));
                    return;
                }

                string format = context.Request.QueryString["format"] ?? "kmz";
                if (format is not ("kmz" or "kml" or "csv"))
                {
                    response.StatusCode = 400;
                    await SendAsync(response, "text/plain; charset=utf-8", "Choose KMZ, KML, or CSV.");
                    return;
                }
                string temp = Path.Combine(Path.GetTempPath(), "MyAPRS-" + Guid.NewGuid().ToString("N") + "." + format);
                try
                {
                    DateTimeOffset start = new(from.ToDateTime(TimeOnly.MinValue));
                    DateTimeOffset end = new(through.AddDays(1).ToDateTime(TimeOnly.MinValue));
                    if (format == "kmz") KmzBuilder.Export(callsign, start, end, temp);
                    else if (format == "kml") KmzBuilder.ExportKml(callsign, start, end, temp);
                    else KmzBuilder.ExportCsv(callsign, start, end, temp);
                    response.ContentType = format switch {
                        "kmz" => "application/vnd.google-earth.kmz",
                        "kml" => "application/vnd.google-earth.kml+xml; charset=utf-8",
                        _ => "text/csv; charset=utf-8"
                    };
                    response.Headers["Content-Disposition"] = $"attachment; filename=\"{callsign}_{from:yyyy-MM-dd}_to_{through:yyyy-MM-dd}.{format}\"";
                    using var file = File.OpenRead(temp);
                    response.ContentLength64 = file.Length;
                    await file.CopyToAsync(response.OutputStream);
                }
                finally { File.Delete(temp); }
            }
            else response.StatusCode = 404;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (!response.OutputStream.CanWrite) return;
            response.StatusCode = 500;
            await SendAsync(response, "text/plain; charset=utf-8", ex.Message);
        }
        finally { response.Close(); }
    }

    private static object[] DailyCounts(string callsign, DateOnly from, DateOnly through)
    {
        int[] counts = new int[through.DayNumber - from.DayNumber + 1];
        string path = Archive.LogPath(callsign);
        if (File.Exists(path))
        {
            using var file = Archive.OpenShared(path);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
            {
                int comma = line.IndexOf(',');
                if (comma < 0 || !DateTimeOffset.TryParse(line[..comma], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var timestamp)) continue;
                int index = DateOnly.FromDateTime(timestamp.LocalDateTime).DayNumber - from.DayNumber;
                if (index >= 0 && index < counts.Length) counts[index]++;
            }
        }
        return counts.Select((count, i) => (object)new { date = from.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), count }).ToArray();
    }

    private static async Task SendAsync(HttpListenerResponse response, string contentType, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    private const string Html = """
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>MyAPRS dashboard</title><style>
body{background:#101724;color:#edf4ff;font:16px system-ui,sans-serif;margin:0;padding:24px}main{max-width:950px;margin:auto}header{display:flex;justify-content:space-between;align-items:center;gap:16px}h1{margin:0}small,.muted{color:#a6b6ca}.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(210px,1fr));gap:12px;margin:24px 0}.card,section{background:#192537;border:1px solid #304055;border-radius:14px;padding:18px}.value{font-size:1.35rem;font-weight:650;margin-top:8px;overflow-wrap:anywhere}input,button,select{font:inherit;padding:9px;border-radius:6px;border:1px solid #536980;background:#122033;color:white}button{background:#245a67;cursor:pointer}form{display:flex;flex-wrap:wrap;align-items:end;gap:12px}label{display:grid;gap:4px}section{margin-top:14px}.chart{display:flex;gap:3px;align-items:end;min-height:230px;overflow-x:auto;padding:12px;background:#132032;border-radius:8px}.bar{background:#65d6bb;flex:1 0 8px;min-width:8px;max-width:50px}.bar.zero{background:#304055;height:2px!important}.summary{margin:12px 0}
</style></head><body><main><header><div><h1>MyAPRS</h1><small>Station tracker · Port 5008</small></div><span id="updated" class="muted">Loading…</span></header>
<div class="grid"><div class="card">Station<div id="call" class="value">—</div></div><div class="card">Connection<div id="state" class="value">—</div></div><div class="card">Last position<div id="last" class="value">—</div></div><div class="card">Logged since start<div id="count" class="value">—</div></div></div>
<section><h2>Positions by date</h2><p class="muted">Daily counts use the server's local dates. Hover or focus a bar for its count.</p><div id="summary" class="summary" aria-live="polite"></div><div id="chart" class="chart" role="img" aria-label="Daily APRS position counts"></div></section>
<section><h2>Explore and export</h2><form id="range"><label>From <input type="date" name="from" required></label><label>Through <input type="date" name="through" required></label><button type="submit">Update chart</button></form>
<form action="/export" method="get" id="export"><input type="hidden" name="from"><input type="hidden" name="through"><label>Download format<select name="format"><option value="kmz">Google Earth KMZ</option><option value="kml">Google Earth KML</option><option value="csv">CSV positions</option></select></label><button type="submit">Download selected dates</button></form><p class="muted">Select up to 367 days, inclusive. CSV keeps the original position fields and timestamps.</p></section><p id="detail" class="muted"></p>
</main><script>
const date=new Date(),day=n=>{const d=new Date(date);d.setDate(d.getDate()+n);return [d.getFullYear(),String(d.getMonth()+1).padStart(2,'0'),String(d.getDate()).padStart(2,'0')].join('-')};
const range=document.getElementById('range'),exportForm=document.getElementById('export');range.elements.through.value=day(0);range.elements.from.value=day(-29);
async function loadChart(){const from=range.elements.from.value,through=range.elements.through.value,summary=document.getElementById('summary'),chart=document.getElementById('chart');
if(!from||!through||through<from){summary.textContent='Choose a valid date range.';return}summary.textContent='Loading counts…';
try{const query=new URLSearchParams({from,through}),r=await fetch('/api/histogram?'+query,{cache:'no-store'});if(!r.ok)throw Error(await r.text());const data=await r.json(),max=Math.max(1,...data.map(x=>x.count));chart.replaceChildren();
for(const item of data){const bar=document.createElement('div');bar.className='bar'+(item.count?'':' zero');bar.style.height=Math.max(2,Math.round(205*item.count/max))+'px';bar.title=item.date+': '+item.count+' positions';bar.setAttribute('aria-label',bar.title);bar.tabIndex=0;chart.append(bar)}
summary.textContent=data.reduce((sum,x)=>sum+x.count,0).toLocaleString()+' positions across '+data.length+' days';chart.setAttribute('aria-label',summary.textContent)}catch(e){summary.textContent=e.message}}
range.addEventListener('submit',e=>{e.preventDefault();loadChart()});exportForm.addEventListener('submit',()=>{exportForm.elements.from.value=range.elements.from.value;exportForm.elements.through.value=range.elements.through.value});
async function refresh(){try{const r=await fetch('/api/status',{cache:'no-store'});if(!r.ok)throw Error('Dashboard unavailable');const d=await r.json(),s=d.status;
document.getElementById('call').textContent=d.callsign;document.getElementById('state').textContent=s?.State??'Unavailable';document.getElementById('last').textContent=s?.LastPacket?new Date(s.LastPacket).toLocaleString():'—';document.getElementById('count').textContent=s?.Logged??'—';document.getElementById('detail').textContent=s?.Detail??'';document.getElementById('updated').textContent='Updated '+new Date().toLocaleTimeString()
}catch(e){document.getElementById('state').textContent=e.message}}refresh();loadChart();setInterval(refresh,5000);
</script></body></html>
""";
}
