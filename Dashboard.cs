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
                await SendAsync(response, "application/json", JsonSerializer.Serialize(new { callsign = Archive.Settings().Callsign, status, points = RecentPoints() }));
            }
            else if (path == "/export")
            {
                var query = context.Request.QueryString;
                if (!DateOnly.TryParseExact(query["from"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
                    !DateOnly.TryParseExact(query["through"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var through) ||
                    through < from || through.DayNumber - from.DayNumber > 366)
                { response.StatusCode = 400; await SendAsync(response, "text/plain", "Choose a valid date range of at most one year."); return; }
                string callsign = Archive.Settings().Callsign;
                string temp = Path.Combine(Path.GetTempPath(), "MyAPRS-" + Guid.NewGuid().ToString("N") + ".kmz");
                try
                {
                    KmzBuilder.Export(callsign, from.ToDateTime(TimeOnly.MinValue), through.AddDays(1).ToDateTime(TimeOnly.MinValue), temp);
                    response.ContentType = "application/vnd.google-earth.kmz";
                    response.Headers["Content-Disposition"] = $"attachment; filename=\"{callsign}_{from:yyyy-MM-dd}.kmz\"";
                    using var file = File.OpenRead(temp);
                    response.ContentLength64 = file.Length;
                    await file.CopyToAsync(response.OutputStream);
                }
                finally { File.Delete(temp); }
            }
            else { response.StatusCode = 404; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (!response.OutputStream.CanWrite) return;
            response.StatusCode = 500;
            await SendAsync(response, "text/plain", ex.Message);
        }
        finally { response.Close(); }
    }

    private static object[] RecentPoints()
    {
        string path = Archive.LogPath(Archive.Settings().Callsign);
        if (!File.Exists(path)) return [];
        var points = new Queue<object>();
        using var file = Archive.OpenShared(path);
        // Read the tail instead of rescanning years of history on every refresh.
        if (file.Length > 262144) file.Seek(-262144, SeekOrigin.End);
        using var reader = new StreamReader(file);
        if (file.Position > 0) reader.ReadLine(); // discard partial first row
        while (reader.ReadLine() is { } line)
        {
            string[] columns = line.Split(',');
            if (columns.Length < 7 || !DateTimeOffset.TryParse(columns[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time) ||
                !double.TryParse(columns[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                !double.TryParse(columns[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double lng) ||
                !double.IsFinite(lat) || !double.IsFinite(lng) || lat is < -90 or > 90 || lng is < -180 or > 180) continue;
            points.Enqueue(new { time, lat, lng });
            if (points.Count > 500) points.Dequeue();
        }
        return points.ToArray();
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
body{background:#101724;color:#edf4ff;font:16px system-ui,sans-serif;margin:0;padding:24px}main{max-width:950px;margin:auto}header{display:flex;justify-content:space-between;align-items:center;gap:16px}h1{margin:0}small,.muted{color:#a6b6ca}.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(210px,1fr));gap:12px;margin:24px 0}.card,section{background:#192537;border:1px solid #304055;border-radius:14px;padding:18px}.value{font-size:1.35rem;font-weight:650;margin-top:8px;overflow-wrap:anywhere}svg{width:100%;height:300px;background:#132032;border-radius:8px}.route{fill:none;stroke:#65d6bb;stroke-width:2}circle{fill:#ffe08a}input,button{font:inherit;padding:9px;border-radius:6px;border:1px solid #536980;background:#122033;color:white}button{background:#245a67;cursor:pointer}form{display:flex;flex-wrap:wrap;align-items:end;gap:12px}label{display:grid;gap:4px}section{margin-top:14px}
</style></head><body><main><header><div><h1>MyAPRS</h1><small>Station tracker · Port 5008</small></div><span id="updated" class="muted">Loading…</span></header>
<div class="grid"><div class="card">Station<div id="call" class="value">—</div></div><div class="card">Connection<div id="state" class="value">—</div></div><div class="card">Last position<div id="last" class="value">—</div></div><div class="card">Logged since start<div id="count" class="value">—</div></div></div>
<section><h2>Recent route</h2><p id="routeInfo" class="muted"></p><svg id="plot" viewBox="0 0 800 300" role="img" aria-label="Plot of recent positions"></svg><p class="muted">Most recent 500 recorded positions. Shape is scaled to fit; it is not a street map.</p></section>
<section><h2>Export Google Earth KMZ</h2><form action="/export" method="get"><label>From <input type="date" name="from" required></label><label>Through <input type="date" name="through" required></label><button>Download KMZ</button></form></section><p id="detail" class="muted"></p>
</main><script>
const date = new Date(), day = n => {const d=new Date(date);d.setDate(d.getDate()+n);return [d.getFullYear(),String(d.getMonth()+1).padStart(2,'0'),String(d.getDate()).padStart(2,'0')].join('-')};
document.querySelector('[name="through"]').value=day(0);document.querySelector('[name="from"]').value=day(-1);
async function refresh(){try{const r=await fetch('/api/status',{cache:'no-store'});if(!r.ok)throw Error('Dashboard unavailable');const d=await r.json(),s=d.status;
document.getElementById('call').textContent=d.callsign;document.getElementById('state').textContent=s?.State??'Unavailable';document.getElementById('last').textContent=s?.LastPacket?new Date(s.LastPacket).toLocaleString():'—';document.getElementById('count').textContent=s?.Logged??'—';document.getElementById('detail').textContent=s?.Detail??'';document.getElementById('updated').textContent='Updated '+new Date().toLocaleTimeString();
const p=d.points,svg=document.getElementById('plot');svg.replaceChildren();document.getElementById('routeInfo').textContent=p.length?`${p.length} positions · Last ${new Date(p[p.length-1].time).toLocaleString()}`:'No recorded positions yet';if(!p.length)return;
const minX=Math.min(...p.map(x=>x.lng)),maxX=Math.max(...p.map(x=>x.lng)),minY=Math.min(...p.map(x=>x.lat)),maxY=Math.max(...p.map(x=>x.lat)),scale=Math.min(760/(maxX-minX||1),260/(maxY-minY||1)),xy=x=>[400+(x.lng-(minX+maxX)/2)*scale,150-(x.lat-(minY+maxY)/2)*scale],ns='http://www.w3.org/2000/svg';
const line=document.createElementNS(ns,'polyline');line.setAttribute('class','route');line.setAttribute('points',p.map(x=>xy(x).join(',')).join(' '));svg.append(line);const dot=document.createElementNS(ns,'circle');const [cx,cy]=xy(p[p.length-1]);dot.setAttribute('cx',cx);dot.setAttribute('cy',cy);dot.setAttribute('r',5);svg.append(dot)
}catch(e){document.getElementById('state').textContent=e.message}}refresh();setInterval(refresh,5000);
</script></body></html>
""";
}
