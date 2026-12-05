using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PrintBar
{
    public interface IPrinterClient { Task<PrinterStatus> FetchAsync(CancellationToken ct); }

    /// Client Moonraker (Klipper). Fonctionne aussi contre le simulateur intégré.
    public class MoonrakerClient : IPrinterClient
    {
        readonly HttpClient http;
        readonly string baseUrl;

        public MoonrakerClient(PrinterCfg cfg)
        {
            baseUrl = cfg.Url.TrimEnd('/');
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            if (!string.IsNullOrWhiteSpace(cfg.ApiKey)) http.DefaultRequestHeaders.Add("X-Api-Key", cfg.ApiKey);
        }

        public async Task<PrinterStatus> FetchAsync(CancellationToken ct)
        {
            var s = new PrinterStatus();
            try
            {
                var resp = await http.GetAsync(baseUrl + "/printer/objects/query?print_stats&virtual_sdcard&display_status&extruder&heater_bed", ct);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync();
                var root = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
                var st = Obj(Obj(root, "result"), "status");
                if (st == null) throw new Exception("Réponse inattendue de l'API");

                var ps = Obj(st, "print_stats");
                string state = Str(ps, "state");
                s.FileName = Str(ps, "filename");
                s.Elapsed = TimeSpan.FromSeconds(Num(ps, "print_duration"));
                s.Message = Str(ps, "message");
                var info = Obj(ps, "info");
                s.Layer = (int)Num(info, "current_layer");
                s.TotalLayers = (int)Num(info, "total_layer");

                double p = Num(Obj(st, "display_status"), "progress");
                if (p <= 0) p = Num(Obj(st, "virtual_sdcard"), "progress");
                s.Progress = Fmt.Clamp(p, 0, 1);

                var ex = Obj(st, "extruder"); s.ExtTemp = Num(ex, "temperature"); s.ExtTarget = Num(ex, "target");
                var bd = Obj(st, "heater_bed"); s.BedTemp = Num(bd, "temperature"); s.BedTarget = Num(bd, "target");

                s.State = state switch
                {
                    "printing" => PState.Printing,
                    "paused" => PState.Paused,
                    "complete" => PState.Complete,
                    "cancelled" => PState.Cancelled,
                    "error" => PState.Error,
                    _ => PState.Idle,
                };

                if (s.Progress > 0.01 && s.Elapsed.TotalSeconds > 30)
                    s.Remaining = TimeSpan.FromSeconds(s.Elapsed.TotalSeconds / s.Progress - s.Elapsed.TotalSeconds);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var inner = e; while (inner.InnerException != null) inner = inner.InnerException;
                s = new PrinterStatus { State = PState.Offline, Message = inner.Message };
            }
            return s;
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> d, string n) =>
            d != null && d.TryGetValue(n, out var v) ? v as Dictionary<string, object> : null;
        static string Str(Dictionary<string, object> d, string n) =>
            d != null && d.TryGetValue(n, out var v) && v is string str ? str : "";
        static double Num(Dictionary<string, object> d, string n)
        {
            if (d == null || !d.TryGetValue(n, out var v) || v == null) return 0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }
    }

    /// Fausse imprimante : mini serveur HTTP local qui répond au format Moonraker.
    /// Cycle : chauffe -> impression (avec une pause à 55 %) -> terminé -> repos -> fichier suivant.
    public class MockPrinterServer : IDisposable
    {
        readonly TcpListener listener;
        readonly CancellationTokenSource cts = new CancellationTokenSource();
        readonly DateTime t0;
        readonly double speed;

        static readonly (string file, double simSeconds, int layers)[] Jobs =
        {
            ("support_moteur_NEMA17_v3.gcode", 2 * 3600 + 14 * 60, 312),
            ("boitier_capteur_PETG.gcode", 47 * 60, 140),
            ("eprouvette_A1_x5_PA-CF.gcode", 3 * 3600 + 5 * 60, 410),
        };

        // durées réelles (secondes) des phases hors impression
        const double HeatReal = 10, PauseReal = 8, CompleteReal = 15, StandbyReal = 10;
        const double PauseAt = 0.55;

        public MockPrinterServer(int port, double speed, double offsetSeconds = 0)
        {
            this.speed = Math.Max(1, speed);
            t0 = DateTime.UtcNow.AddSeconds(-offsetSeconds);
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _ = AcceptLoop();
        }

        async Task AcceptLoop()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Handle(c));
            }
        }

        void Handle(TcpClient c)
        {
            using (c)
            {
                try
                {
                    c.ReceiveTimeout = 3000;
                    var ns = c.GetStream();
                    var buf = new byte[4096];
                    var sb = new StringBuilder();
                    while (!sb.ToString().Contains("\r\n\r\n"))
                    {
                        int n = ns.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                        if (sb.Length > 16384) break;
                    }
                    var first = sb.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None)[0].Split(' ');
                    string path = first.Length > 1 ? first[1] : "/";

                    string body, type = "application/json";
                    int code = 200;
                    if (path.StartsWith("/printer/objects/query")) body = Snapshot();
                    else if (path == "/" || path.StartsWith("/index")) { body = Html(); type = "text/html; charset=utf-8"; }
                    else if (path.StartsWith("/server/info")) body = "{\"result\":{\"klippy_state\":\"ready\",\"mock\":true}}";
                    else { code = 404; body = "{\"error\":\"not found\"}"; }

                    var bytes = Encoding.UTF8.GetBytes(body);
                    var head = $"HTTP/1.1 {code} {(code == 200 ? "OK" : "Not Found")}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";
                    var hb = Encoding.ASCII.GetBytes(head);
                    ns.Write(hb, 0, hb.Length);
                    ns.Write(bytes, 0, bytes.Length);
                }
                catch { }
            }
        }

        string Snapshot()
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;

            // trouver le job courant dans le cycle
            int idx = 0; double t = now;
            while (true)
            {
                var j = Jobs[idx % Jobs.Length];
                double cycle = HeatReal + j.simSeconds / speed + PauseReal + CompleteReal + StandbyReal;
                if (t < cycle) break;
                t -= cycle; idx++;
            }
            var job = Jobs[idx % Jobs.Length];
            double printReal = job.simSeconds / speed;

            string state; double progress = 0, printDur = 0, extT, extTgt = 215, bedT, bedTgt = 60;
            double pauseStart = HeatReal + printReal * PauseAt;

            if (t < HeatReal)
            {
                state = "printing";
                double k = t / HeatReal;
                extT = 25 + (extTgt - 25) * Math.Min(1, k * 1.05);
                bedT = 25 + (bedTgt - 25) * Math.Min(1, k * 1.3);
            }
            else if (t < pauseStart)
            {
                state = "printing";
                double pt = t - HeatReal;
                progress = pt / printReal; printDur = pt * speed;
                extT = extTgt + Math.Sin(now * 1.7) * 0.8; bedT = bedTgt + Math.Sin(now * 0.9) * 0.3;
            }
            else if (t < pauseStart + PauseReal)
            {
                state = "paused";
                progress = PauseAt; printDur = printReal * PauseAt * speed;
                extT = extTgt - 2; bedT = bedTgt;
            }
            else if (t < HeatReal + printReal + PauseReal)
            {
                state = "printing";
                double pt = t - HeatReal - PauseReal;
                progress = pt / printReal; printDur = pt * speed;
                extT = extTgt + Math.Sin(now * 1.7) * 0.8; bedT = bedTgt + Math.Sin(now * 0.9) * 0.3;
            }
            else if (t < HeatReal + printReal + PauseReal + CompleteReal)
            {
                state = "complete";
                progress = 1; printDur = job.simSeconds;
                double k = (t - HeatReal - printReal - PauseReal) / CompleteReal;
                extTgt = 0; bedTgt = 0;
                extT = 215 - 120 * k; bedT = 60 - 15 * k;
            }
            else
            {
                state = "standby";
                extTgt = 0; bedTgt = 0; extT = 40; bedT = 35;
            }

            progress = Fmt.Clamp(progress, 0, 1);
            int layer = progress > 0 ? Math.Max(1, (int)Math.Ceiling(progress * job.layers)) : 0;

            var obj = new
            {
                result = new
                {
                    eventtime = now,
                    status = new
                    {
                        print_stats = new
                        {
                            filename = state == "standby" ? "" : job.file,
                            state,
                            print_duration = printDur,
                            total_duration = printDur + 300,
                            message = "",
                            info = new { current_layer = layer, total_layer = job.layers },
                        },
                        virtual_sdcard = new { progress, is_active = state == "printing" },
                        display_status = new { progress, message = (string)null },
                        extruder = new { temperature = Math.Round(extT, 1), target = extTgt },
                        heater_bed = new { temperature = Math.Round(bedT, 1), target = bedTgt },
                    }
                }
            };
            return new JavaScriptSerializer().Serialize(obj);
        }

        static string Html() =>
            "<!doctype html><meta charset=utf-8><title>Imprimante simulée</title>" +
            "<body style='font:14px Segoe UI,sans-serif;background:#202020;color:#eee;padding:24px'>" +
            "<h2>Imprimante simulée (PrintBar)</h2><p>Réponse brute de <code>/printer/objects/query</code>, rafraîchie chaque seconde :</p>" +
            "<pre id=o style='background:#111;padding:12px;border-radius:6px'></pre>" +
            "<script>async function f(){const r=await fetch('/printer/objects/query?print_stats');" +
            "document.getElementById('o').textContent=JSON.stringify(await r.json(),null,2)}f();setInterval(f,1000)</script>";

        public void Dispose()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
        }
    }
}
