using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PrintBar
{
    /// Client de l'API CosmOS (Cosmyx / Distrifab) : /api/printer/stats + /api/job/
    public class CosmosClient : IPrinterClient
    {
        readonly HttpClient http;
        readonly string baseUrl;
        readonly string timeUnit;     // "auto" | "s" | "min"  (unité de print_time / eta)
        double? factor;               // secondes par unité, déterminé en mode auto
        string serial = "", model = "", firmware = "";
        bool deviceUnsupported;       // anciennes versions CosmOS : pas de /api/machine/device
        DateTime nextDeviceTry = DateTime.MinValue;

        public CosmosClient(PrinterCfg cfg)
        {
            baseUrl = cfg.Url.TrimEnd('/');
            timeUnit = (cfg.TimeUnit ?? "auto").ToLowerInvariant();
            if (timeUnit == "s") factor = 1; else if (timeUnit == "min") factor = 60;
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            if (!string.IsNullOrWhiteSpace(cfg.ApiKey)) http.DefaultRequestHeaders.Add("X-Api-Key", cfg.ApiKey);
        }

        async Task<Dictionary<string, object>> Get(string path, CancellationToken ct)
        {
            var r = await http.GetAsync(baseUrl + path, ct);
            r.EnsureSuccessStatusCode();
            var t = await r.Content.ReadAsStringAsync();
            return new JavaScriptSerializer().DeserializeObject(t) as Dictionary<string, object>;
        }

        public async Task<PrinterStatus> FetchAsync(CancellationToken ct)
        {
            var s = new PrinterStatus();
            try
            {
                var stats = await Get("/api/printer/stats", ct);
                if (stats == null) throw new Exception("Réponse vide de /api/printer/stats");
                Dictionary<string, object> last = null;
                try { last = await Get("/api/job/", ct); } catch { }

                if (serial.Length == 0 && DateTime.UtcNow >= nextDeviceTry)
                {
                    nextDeviceTry = DateTime.UtcNow.AddSeconds(60);
                    await ReadIdentity(ct);
                }
                s.Serial = serial; s.Model = model; s.Firmware = firmware;

                double now = (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                string status = Str(stats, "status").ToLowerInvariant();
                var job = Obj(stats, "job");

                s.State = MapState(status);
                s.Message = s.State == PState.Error || s.State == PState.Offline ? status : "";
                s.FileName = Str(job, "filename");
                double? prog = NumN(job, "progress");
                s.Progress = prog.HasValue ? Fmt.Clamp(prog.Value / 100.0, 0, 1) : 0;
                s.Layer = (int)(NumN(job, "layer") ?? 0);
                s.TotalLayers = (int)(NumN(job, "total_layers") ?? 0);

                ReadTemps(stats, s);

                bool active = s.State == PState.Printing || s.State == PState.Paused;
                double? start = NumN(last, "start");
                double? elapsedFromStart = active && start > 0 && now - start.Value < 7 * 86400 ? now - start.Value : (double?)null;
                double? pt = NumN(job, "print_time");
                double? eta = NumN(job, "eta");

                // unité de print_time / eta : déterminée en comparant à l'heure de début du job
                if (!factor.HasValue && elapsedFromStart > 120 && pt > 0)
                {
                    double e = elapsedFromStart.Value;
                    factor = Math.Abs(pt.Value * 60 - e) < Math.Abs(pt.Value - e) ? 60 : 1;
                    Program.Info($"CosmOS : unité de print_time/eta déduite = {(factor == 60 ? "minutes" : "secondes")} (print_time={pt}, écoulé={e:0} s)");
                }
                double f = factor ?? 60; // à défaut : minutes (observé sur CosmOS 1.2.0)

                if (active)
                {
                    s.Elapsed = TimeSpan.FromSeconds(elapsedFromStart ?? (pt ?? 0) * f);
                    if (eta.HasValue && eta.Value >= 0) s.Remaining = TimeSpan.FromSeconds(eta.Value * f);
                    else if (s.Progress > 0.01 && s.Elapsed.TotalSeconds > 30)
                        s.Remaining = TimeSpan.FromSeconds(s.Elapsed.TotalSeconds / s.Progress - s.Elapsed.TotalSeconds);
                }
                else if (s.State == PState.Idle && last != null)
                {
                    // fin récente : on affiche le résultat du dernier job pendant 10 min
                    double? end = NumN(last, "end");
                    string js = Str(last, "status").ToLowerInvariant();
                    if (end > 0 && now - end.Value < 600 && now - end.Value > -60)
                    {
                        if (js.Contains("success") || js.Contains("complete") || js.Contains("done"))
                        { s.State = PState.Complete; s.Progress = 1; }
                        else if (js.Contains("cancel")) s.State = PState.Cancelled;
                        else if (js.Contains("fail") || js.Contains("error")) { s.State = PState.Error; s.Message = js; }
                        if (s.State != PState.Idle)
                        {
                            s.FileName = Str(last, "filename");
                            double? d = NumN(last, "duration");
                            if (d > 0) s.Elapsed = TimeSpan.FromSeconds(d.Value);
                        }
                    }
                    if (s.State == PState.Idle) { s.FileName = ""; s.Layer = s.TotalLayers = 0; s.Progress = 0; }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var inner = e; while (inner.InnerException != null) inner = inner.InnerException;
                s = new PrinterStatus { State = PState.Offline, Message = inner.Message, Serial = serial, Model = model, Firmware = firmware };
            }
            return s;
        }

        /// Identité de la machine : /api/machine/device (logiciel récent, ex. 2.2.0)
        /// sinon /api/machine/profile (ancien logiciel, ex. 1.5.x : serial_number, manager.firmware.version).
        async Task ReadIdentity(CancellationToken ct)
        {
            if (!deviceUnsupported)
            {
                try
                {
                    var r = await http.GetAsync(baseUrl + "/api/machine/device", ct);
                    if (r.StatusCode == System.Net.HttpStatusCode.NotFound || r.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed)
                        deviceUnsupported = true;
                    else if (r.IsSuccessStatusCode)
                    {
                        var dev = new JavaScriptSerializer().DeserializeObject(await r.Content.ReadAsStringAsync()) as Dictionary<string, object>;
                        serial = Str(dev, "serial"); model = Str(dev, "model"); firmware = Str(dev, "software");
                        if (serial.Length > 0) { Program.Info($"{baseUrl} : SN {serial} via /api/machine/device ({model} {firmware})"); return; }
                    }
                }
                catch { }
            }
            try
            {
                var prof = await Get("/api/machine/profile", ct);
                string sn = Str(prof, "serial_number");
                if (sn.Length > 0) serial = sn;
                if (model.Length == 0) model = Str(prof, "model");
                if (firmware.Length == 0)
                    firmware = Str(Obj(Obj(Obj(prof, "equipment_properties"), "manager"), "firmware"), "version");
                if (serial.Length > 0) Program.Info($"{baseUrl} : SN {serial} via /api/machine/profile ({model} {firmware})");
            }
            catch { }
        }

        static PState MapState(string st)
        {
            if (st.Contains("paus")) return PState.Paused;           // paused, pausing
            if (st.Contains("cancel")) return PState.Cancelled;      // cancelling
            if (st.Contains("print") || st.Contains("resum") || st.Contains("start") || st.Contains("busy")) return PState.Printing;
            if (st.Contains("error") || st.Contains("fail")) return PState.Error;
            if (st.Contains("offline") || st.Contains("disconnect") || st.Contains("closed")) return PState.Offline;
            return PState.Idle;                                      // operational, ready, idle, standby…
        }

        static void ReadTemps(Dictionary<string, object> stats, PrinterStatus s)
        {
            if (stats.TryGetValue("heaters", out var hv) && hv is IEnumerable list && !(hv is string))
            {
                bool gotExt = false;
                foreach (var o in list)
                {
                    if (!(o is Dictionary<string, object> h)) continue;
                    string name = Str(h, "name");
                    double act = NumN(h, "actual") ?? 0, tgt = NumN(h, "target") ?? 0;
                    if (name.Equals("Bed", StringComparison.OrdinalIgnoreCase)) { s.BedTemp = act; s.BedTarget = tgt; }
                    else if (name.Equals("Chamber", StringComparison.OrdinalIgnoreCase)) { if (act > -40 && act < 400) s.ChamberTemp = act; }
                    else if (name.StartsWith("T", StringComparison.OrdinalIgnoreCase) && name.Length <= 3)
                    {
                        // buse active = première buse avec une consigne, sinon T0
                        if (!gotExt || (tgt > 0 && s.ExtTarget <= 0)) { s.ExtTemp = act; s.ExtTarget = tgt; gotExt = true; }
                    }
                }
                if (gotExt) return;
            }
            var t = Obj(stats, "temperature");
            s.BedTemp = NumN(t, "bed") ?? 0;
            if (t != null && t.TryGetValue("nozzles", out var nz) && nz is IEnumerable e && !(nz is string))
                foreach (var v in e) { if (v != null) { s.ExtTemp = Convert.ToDouble(v, CultureInfo.InvariantCulture); break; } }
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> d, string n) =>
            d != null && d.TryGetValue(n, out var v) ? v as Dictionary<string, object> : null;
        static string Str(Dictionary<string, object> d, string n) =>
            d != null && d.TryGetValue(n, out var v) && v is string str ? str : "";
        static double? NumN(Dictionary<string, object> d, string n)
        {
            if (d == null || !d.TryGetValue(n, out var v) || v == null) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return null; }
        }
    }
}
