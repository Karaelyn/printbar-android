using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PrintBar
{
    /// Machine CosmOS trouvée par le scan.
    public class FoundMachine
    {
        public string Ip, Model = "", Serial = "", Firmware = "";
        public bool AlreadyAdded;
    }

    /// Recherche des machines CosmOS sur le réseau local.
    public static class NetScanner
    {
        /// Sous-réseaux /24 des cartes réseau actives (ex. « 10.0.0.0/24 »).
        public static List<string> LocalRanges()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                    if (desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vmware") || desc.Contains("wsl") || desc.Contains("vpn")) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = ua.Address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;
                        string r = $"{b[0]}.{b[1]}.{b[2]}.0/24";
                        if (!list.Contains(r)) list.Add(r);
                    }
                }
            }
            catch { }
            return list;
        }

        /// « 10.0.0.0/24 ; 192.168.1.10-60 ; 10.0.1.5 » → liste d'adresses (4096 max).
        public static List<string> Expand(string spec, out string error)
        {
            error = null;
            var ips = new List<string>();
            foreach (var raw in (spec ?? "").Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string part = raw.Trim();
                try
                {
                    if (part.Contains("/"))
                    {
                        var bits = part.Split('/');
                        uint ip = ToUInt(IPAddress.Parse(bits[0]));
                        int prefix = int.Parse(bits[1]);
                        if (prefix < 20 || prefix > 32) { error = $"« {part} » : préfixe /20 à /32 seulement"; return null; }
                        uint mask = prefix == 32 ? 0xFFFFFFFF : ~((1u << (32 - prefix)) - 1);
                        uint net = ip & mask, bc = net | ~mask;
                        for (uint a = prefix >= 31 ? net : net + 1; a <= (prefix >= 31 ? bc : bc - 1); a++) ips.Add(FromUInt(a));
                    }
                    else if (part.Contains("-"))
                    {
                        var bits = part.Split('-');
                        var start = IPAddress.Parse(bits[0]);
                        uint a0 = ToUInt(start), a1;
                        if (bits[1].Contains(".")) a1 = ToUInt(IPAddress.Parse(bits[1]));
                        else a1 = (a0 & 0xFFFFFF00) | uint.Parse(bits[1]);
                        if (a1 < a0 || a1 - a0 > 4096) { error = $"« {part} » : plage invalide"; return null; }
                        for (uint a = a0; a <= a1; a++) ips.Add(FromUInt(a));
                    }
                    else ips.Add(IPAddress.Parse(part).ToString());
                }
                catch { error = $"« {part} » n'est pas une adresse ou une plage valide"; return null; }
            }
            ips = ips.Distinct().ToList();
            if (ips.Count > 4096) { error = "Plus de 4096 adresses : réduis la plage"; return null; }
            return ips;
        }

        static uint ToUInt(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
        static string FromUInt(uint a) => $"{a >> 24}.{(a >> 16) & 255}.{(a >> 8) & 255}.{a & 255}";
        public static uint SortKey(string ip) { try { return ToUInt(IPAddress.Parse(ip)); } catch { return 0; } }

        /// Interroge une adresse : renvoie la machine si c'est une API CosmOS, sinon null.
        public static async Task<FoundMachine> Probe(HttpClient http, string ip, CancellationToken ct)
        {
            string baseUrl = "http://" + ip;
            try
            {
                var r = await http.GetAsync(baseUrl + "/api/version", ct);
                if (!r.IsSuccessStatusCode) return null;
                var v = new JavaScriptSerializer().DeserializeObject(await r.Content.ReadAsStringAsync()) as Dictionary<string, object>;
                if (v == null || !v.ContainsKey("version")) return null;
            }
            catch { return null; }

            var m = new FoundMachine { Ip = ip };
            try
            {
                var r = await http.GetAsync(baseUrl + "/api/machine/device", ct);
                if (r.IsSuccessStatusCode && new JavaScriptSerializer().DeserializeObject(await r.Content.ReadAsStringAsync()) is Dictionary<string, object> d)
                { m.Serial = S(d, "serial"); m.Model = S(d, "model"); m.Firmware = S(d, "software"); }
            }
            catch { }
            if (m.Serial.Length == 0)
            {
                try
                {
                    var r = await http.GetAsync(baseUrl + "/api/machine/profile", ct);
                    if (r.IsSuccessStatusCode && new JavaScriptSerializer().DeserializeObject(await r.Content.ReadAsStringAsync()) is Dictionary<string, object> p)
                    {
                        m.Serial = S(p, "serial_number");
                        if (m.Model.Length == 0) m.Model = S(p, "model");
                        if (m.Firmware.Length == 0 && p.TryGetValue("equipment_properties", out var ep) && ep is Dictionary<string, object> epd
                            && epd.TryGetValue("manager", out var mg) && mg is Dictionary<string, object> mgd
                            && mgd.TryGetValue("firmware", out var fw) && fw is Dictionary<string, object> fwd)
                            m.Firmware = S(fwd, "version");
                    }
                }
                catch { }
            }
            return m;
        }

        static string S(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out var v) && v is string s ? s : "";
    }

    /// Fenêtre « Rechercher des machines sur le réseau ».
    public class ScanDialog : Form
    {
        readonly TextBox rangeBox = new TextBox();
        readonly Button scanBtn = new Button(), addBtn = new Button(), closeBtn = new Button();
        readonly ProgressBar progress = new ProgressBar();
        readonly Label statusLbl = new Label();
        readonly ListView list = new ListView();
        readonly HashSet<string> known;
        CancellationTokenSource cts;
        int found;

        public List<FoundMachine> Selected { get; } = new List<FoundMachine>();

        public ScanDialog(Config cfg, float s)
        {
            known = new HashSet<string>(cfg.Printers.Select(p => p.Host), StringComparer.OrdinalIgnoreCase);
            Text = "PrintBar — Rechercher des machines sur le réseau";
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            MinimizeBox = false; MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size((int)(760 * s), (int)(480 * s));
            MinimumSize = new Size((int)(560 * s), (int)(340 * s));
            int P(float v) => (int)(v * s);

            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = P(40), ColumnCount = 3, Padding = new Padding(P(8), P(8), P(8), 0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.Controls.Add(new Label { Text = "Plage(s) à scanner :", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, P(6), P(6), 0) }, 0, 0);
            rangeBox.Dock = DockStyle.Fill;
            var ranges = NetScanner.LocalRanges();
            rangeBox.Text = ranges.Count > 0 ? string.Join(" ; ", ranges) : "10.0.0.0/24";
            top.Controls.Add(rangeBox, 1, 0);
            scanBtn.Text = "Scanner"; scanBtn.AutoSize = true; scanBtn.Margin = new Padding(P(6), 0, 0, 0);
            top.Controls.Add(scanBtn, 2, 0);

            var hint = new Label
            {
                Dock = DockStyle.Top, Height = P(22), Padding = new Padding(P(10), P(2), P(8), 0), ForeColor = SystemColors.GrayText,
                Text = "Formats : 10.0.0.0/24  ·  10.0.0.100-200  ·  10.0.0.166  (séparés par « ; »)"
            };

            list.Dock = DockStyle.Fill; list.View = View.Details; list.CheckBoxes = true; list.FullRowSelect = true; list.GridLines = false;
            list.HideSelection = false;
            list.Columns.Add("Adresse", P(120)); list.Columns.Add("Modèle", P(110)); list.Columns.Add("N° de série", P(110));
            list.Columns.Add("Logiciel", P(250)); list.Columns.Add("", P(130));
            list.ItemCheck += (_, e) => { if (list.Items[e.Index].Tag is FoundMachine fm && fm.AlreadyAdded) e.NewValue = CheckState.Unchecked; };
            list.ItemChecked += (_, __) => UpdateAddBtn();
            var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(P(8), P(4), P(8), P(4)) };
            listHost.Controls.Add(list);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = P(44), ColumnCount = 4, Padding = new Padding(P(8), P(4), P(8), P(8)) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(160)));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var statusPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = new Padding(0) };
            statusLbl.AutoSize = true; statusLbl.Anchor = AnchorStyles.Left; statusLbl.Text = "Prêt.";
            bottom.Controls.Add(statusLbl, 0, 0);
            progress.Dock = DockStyle.Fill; progress.Margin = new Padding(P(6), P(6), P(6), P(6));
            bottom.Controls.Add(progress, 1, 0);
            addBtn.Text = "Ajouter la sélection"; addBtn.AutoSize = true; addBtn.Enabled = false;
            closeBtn.Text = "Fermer"; closeBtn.AutoSize = true; closeBtn.DialogResult = DialogResult.Cancel;
            bottom.Controls.Add(addBtn, 2, 0); bottom.Controls.Add(closeBtn, 3, 0);

            Controls.Add(listHost); Controls.Add(hint); Controls.Add(top); Controls.Add(bottom);
            AcceptButton = scanBtn; CancelButton = closeBtn;

            scanBtn.Click += (_, __) => { if (cts != null) cts.Cancel(); else StartScan(); };
            addBtn.Click += (_, __) =>
            {
                foreach (ListViewItem it in list.CheckedItems) if (it.Tag is FoundMachine fm && !fm.AlreadyAdded) Selected.Add(fm);
                DialogResult = DialogResult.OK;
            };
            Shown += (_, __) => StartScan();
            FormClosing += (_, __) => cts?.Cancel();
        }

        void UpdateAddBtn()
        {
            int n = list.CheckedItems.Cast<ListViewItem>().Count(it => it.Tag is FoundMachine fm && !fm.AlreadyAdded);
            addBtn.Enabled = n > 0;
            addBtn.Text = n > 0 ? $"Ajouter la sélection ({n})" : "Ajouter la sélection";
        }

        async void StartScan()
        {
            var ips = NetScanner.Expand(rangeBox.Text, out string err);
            if (ips == null) { statusLbl.Text = err; return; }
            if (ips.Count == 0) { statusLbl.Text = "Aucune adresse à scanner."; return; }

            list.Items.Clear(); found = 0; UpdateAddBtn();
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            scanBtn.Text = "Arrêter"; rangeBox.Enabled = false;
            progress.Maximum = ips.Count; progress.Value = 0;
            statusLbl.Text = $"Scan de {ips.Count} adresses…";

            var handler = new HttpClientHandler { UseProxy = false };
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(1500) })
            using (var gate = new SemaphoreSlim(64))
            {
                int done = 0;
                var tasks = ips.Select(async ip =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        if (ct.IsCancellationRequested) return;
                        var m = await NetScanner.Probe(http, ip, ct);
                        if (m != null && !IsDisposed) BeginInvoke(new Action(() => AddRow(m)));
                    }
                    finally
                    {
                        gate.Release();
                        int d = Interlocked.Increment(ref done);
                        if (!IsDisposed) try { BeginInvoke(new Action(() => { if (!IsDisposed) progress.Value = Math.Min(progress.Maximum, d); })); } catch { }
                    }
                }).ToList();
                try { await Task.WhenAll(tasks); } catch { }
            }

            if (IsDisposed) return;
            bool stopped = ct.IsCancellationRequested;
            cts = null;
            scanBtn.Text = "Scanner"; rangeBox.Enabled = true;
            int fresh = list.Items.Cast<ListViewItem>().Count(it => it.Tag is FoundMachine fm && !fm.AlreadyAdded);
            statusLbl.Text = (stopped ? "Scan arrêté. " : "Scan terminé. ") +
                (found == 0 ? "Aucune machine CosmOS trouvée." : $"{found} machine(s) trouvée(s), dont {fresh} nouvelle(s).");
        }

        void AddRow(FoundMachine m)
        {
            if (IsDisposed) return;
            found++;
            m.AlreadyAdded = known.Contains(m.Ip);
            var it = new ListViewItem(new[] { m.Ip, m.Model, m.Serial, m.Firmware, m.AlreadyAdded ? "déjà dans la liste" : "nouvelle" }) { Tag = m };
            if (m.AlreadyAdded) it.ForeColor = SystemColors.GrayText;
            // insertion triée par adresse
            int pos = 0;
            uint key = NetScanner.SortKey(m.Ip);
            while (pos < list.Items.Count && NetScanner.SortKey(list.Items[pos].Text) < key) pos++;
            list.Items.Insert(pos, it);
            it.Checked = !m.AlreadyAdded;
            UpdateAddBtn();
        }
    }
}
