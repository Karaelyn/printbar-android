using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PrintBar
{
    public enum PState { Offline, Idle, Printing, Paused, Complete, Cancelled, Error }

    public class PrinterStatus
    {
        public PState State = PState.Offline;
        public double Progress;            // 0..1
        public string FileName = "";
        public TimeSpan Elapsed;
        public TimeSpan? Remaining;
        public int Layer, TotalLayers;
        public double ExtTemp, ExtTarget, BedTemp, BedTarget;
        public double? ChamberTemp;
        public string Message = "";
        public string Serial = "", Model = "", Firmware = "";
        public DateTime Updated = DateTime.Now;

        public bool IsHeating => State == PState.Printing && Progress < 0.001 && ExtTarget > 0 && ExtTemp < ExtTarget - 3;
        public bool Active => State == PState.Printing || State == PState.Paused;
    }

    /// Une machine surveillée.
    public class PrinterCfg
    {
        public string Name { get; set; } = "";
        /// "cosmos" (API CosmOS Cosmyx), "moonraker" (Klipper) ou "mock" (simulée)
        public string Mode { get; set; } = "cosmos";
        public string Url { get; set; } = "";
        /// URL ouverte au clic. Vide = {Url}/mission-control-viewer/
        public string ClickUrl { get; set; } = "";
        public string ApiKey { get; set; } = "";
        /// Unité de print_time / eta de l'API CosmOS : "auto", "s" ou "min"
        public string TimeUnit { get; set; } = "auto";

        public string Host
        {
            get { try { return new Uri(Url).Host; } catch { return Url; } }
        }

        /// Nom affiché : Name du JSON, sinon « IP · fin du SN » (ou l'IP seule tant que le SN est inconnu).
        public string Label(PrinterStatus s)
        {
            if (!string.IsNullOrWhiteSpace(Name)) return Name;
            string sn = SnTail(s?.Serial);
            return sn.Length > 0 ? $"{Host} · {sn}" : Host;
        }

        public static string SnTail(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return "";
            serial = serial.Trim();
            int i = serial.LastIndexOf('-');
            if (i >= 0 && i < serial.Length - 1) return serial.Substring(i + 1);
            return serial.Length > 5 ? serial.Substring(serial.Length - 5) : serial;
        }

        public string ResolvedClickUrl
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(ClickUrl)) return ClickUrl;
                if (Mode == "mock") return Url;
                try { var u = new Uri(Url); return $"{u.Scheme}://{u.Host}/mission-control-viewer/"; }
                catch { return Url.TrimEnd('/') + "/mission-control-viewer/"; }
            }
        }
    }

    public class Config
    {
        public List<PrinterCfg> Printers { get; set; } = new List<PrinterCfg>();
        public int PollMs { get; set; } = 2000;
        /// "dim" = segment grisé quand la machine est au repos, "hide" = masqué
        public string Idle { get; set; } = "dim";
        public bool Notify { get; set; } = true;
        /// Largeur max d'un segment machine (px à 100 %)
        public int PrinterWidth { get; set; } = 170;
        /// Accélération de la simulation (1 = temps réel)
        public double MockSpeed { get; set; } = 20;
        /// "auto" = anneaux compacts quand les segments ne tiennent pas, "always", "never"
        public string Compact { get; set; } = "auto";
        /// "priority" = machines actives en premier, "manual" = ordre du fichier (réglé par glisser-déposer)
        public string Sort { get; set; } = "priority";

        // --- ancien format (v0.1-v0.4, une seule machine) : repris automatiquement ---
        public string Mode { get; set; }
        public string Url { get; set; }
        public string WebUiUrl { get; set; }
        public string ApiKey { get; set; }
        public string TimeUnit { get; set; }
        public int MaxWidth { get; set; }


        public static string FilePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "printbar.json");

        public static Config Load()
        {
            Config c = null;
            try
            {
                if (File.Exists(FilePath))
                    c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(FilePath, Encoding.UTF8));
            }
            catch (Exception e) { Program.Info("printbar.json illisible : " + e.Message); }

            if (c == null)
            {
                c = new Config();
                if (!File.Exists(FilePath))
                    try { File.WriteAllText(FilePath, DefaultFile, new UTF8Encoding(false)); } catch { }
            }

            if (c.Printers == null) c.Printers = new List<PrinterCfg>();
            c.Printers.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Url));
            if (c.Printers.Count == 0 && !string.IsNullOrWhiteSpace(c.Url))
                c.Printers.Add(new PrinterCfg { Mode = c.Mode ?? "cosmos", Url = c.Url, ApiKey = c.ApiKey ?? "", TimeUnit = c.TimeUnit ?? "auto" });
            if (c.Printers.Count == 0)
                c.Printers.Add(new PrinterCfg { Name = "Démo", Mode = "mock", Url = "http://127.0.0.1:7125" });
            foreach (var p in c.Printers)
            {
                p.Mode = (p.Mode ?? "cosmos").Trim().ToLowerInvariant();
                p.Url = NormalizeUrl(p.Url, p.Mode);
            }
            return c;
        }

        /// Réécrit printbar.json (ordre des machines, ajouts du scan…). Une copie .bak est faite à la 1re écriture.
        public void Save()
        {
            string Q(string v) => new JavaScriptSerializer().Serialize(v ?? "");
            var sb = new StringBuilder();
            sb.Append("{\r\n  \"Printers\": [\r\n");
            for (int i = 0; i < Printers.Count; i++)
            {
                var p = Printers[i];
                sb.Append($"    {{ \"Name\": {Q(p.Name)}, \"Mode\": {Q(p.Mode)}, \"Url\": {Q(p.Url)}");
                if (!string.IsNullOrWhiteSpace(p.ClickUrl)) sb.Append($", \"ClickUrl\": {Q(p.ClickUrl)}");
                if (!string.IsNullOrWhiteSpace(p.ApiKey)) sb.Append($", \"ApiKey\": {Q(p.ApiKey)}");
                if (!string.IsNullOrWhiteSpace(p.TimeUnit) && p.TimeUnit != "auto") sb.Append($", \"TimeUnit\": {Q(p.TimeUnit)}");
                sb.Append(i < Printers.Count - 1 ? " },\r\n" : " }\r\n");
            }
            sb.Append("  ],\r\n");
            sb.Append($"  \"PollMs\": {PollMs},\r\n  \"Idle\": {Q(Idle)},\r\n  \"Notify\": {(Notify ? "true" : "false")},\r\n");
            sb.Append($"  \"PrinterWidth\": {PrinterWidth},\r\n  \"Compact\": {Q(Compact)},\r\n  \"Sort\": {Q(Sort)}");
            if (Printers.Exists(p => p.Mode == "mock")) sb.Append($",\r\n  \"MockSpeed\": {MockSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            sb.Append("\r\n}\r\n");
            try
            {
                string bak = FilePath + ".bak";
                if (File.Exists(FilePath) && !File.Exists(bak)) File.Copy(FilePath, bak);
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) { Program.Info("Écriture de printbar.json impossible : " + e.Message); }
        }

        /// Accepte « 10.0.0.166 », « 10.0.0.166/ », « http://10.0.0.166/api/docs », espaces parasites…
        /// et renvoie « http://10.0.0.166 » (port conservé s'il est donné).
        public static string NormalizeUrl(string url, string mode)
        {
            string u = (url ?? "").Trim().Trim('"').Trim();
            if (u.Length == 0) return u;
            if (!u.Contains("://")) u = "http://" + u;
            try
            {
                var uri = new Uri(u);
                string b = $"{uri.Scheme}://{uri.Host}" + (uri.IsDefaultPort ? "" : $":{uri.Port}");
                // Moonraker/mock : on garde le chemin éventuel ; CosmOS : l'API est toujours à la racine (/api/...)
                if (mode != "cosmos" && uri.AbsolutePath.Length > 1) b += uri.AbsolutePath.TrimEnd('/');
                return b;
            }
            catch { return u.TrimEnd('/'); }
        }

        const string DefaultFile = @"{
  ""Printers"": [
    { ""Name"": ""Démo 1"", ""Mode"": ""mock"", ""Url"": ""http://127.0.0.1:7125"" },
    { ""Name"": ""Démo 2"", ""Mode"": ""mock"", ""Url"": ""http://127.0.0.1:7126"" }
  ],
  ""PollMs"": 2000,
  ""Idle"": ""dim"",
  ""Notify"": true,
  ""PrinterWidth"": 170,
  ""MockSpeed"": 20
}
";
    }

    internal static class Fmt
    {
        public static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);

        public static string Dur(TimeSpan t)
        {
            if (t.TotalSeconds < 60) return $"{Math.Max(0, (int)t.TotalSeconds)} s";
            if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes} min";
            return $"{(int)t.TotalHours} h {t.Minutes:00}";
        }

        public static string Name(string f)
        {
            if (string.IsNullOrEmpty(f)) return "";
            f = Path.GetFileName(f.Replace('\\', '/'));
            foreach (var ext in new[] { ".gcode", ".gco", ".bgcode", ".g" })
                if (f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return f.Substring(0, f.Length - ext.Length);
            return f;
        }

        public static string StateText(PrinterStatus s) => s.State switch
        {
            PState.Printing => s.IsHeating ? "Chauffe" : "Impression",
            PState.Paused => "En pause",
            PState.Complete => "Terminé",
            PState.Cancelled => "Annulé",
            PState.Error => "Erreur",
            PState.Idle => "Prête",
            _ => "Hors ligne",
        };
    }
}
