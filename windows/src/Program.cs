using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: System.Reflection.AssemblyTitle("PrintBar")]
[assembly: System.Reflection.AssemblyVersion("0.9.0.0")]

namespace PrintBar
{
    internal static partial class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr v);

        [STAThread]
        static void Main()
        {
            using var mutex = new Mutex(true, "PrintBar.SingleInstance", out bool first);
            if (!first) return;
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } // Per-Monitor V2
            System.Windows.Forms.Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            System.Windows.Forms.Application.ThreadException += (_, e) => Log(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
            System.Windows.Forms.Application.Run(new PrintBarApp());
        }

        static readonly object logLock = new object();

        internal static void Info(string m)
        {
            lock (logLock)
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "printbar.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {m}\r\n"); } catch { }
        }

        internal static void Log(Exception e) => Info(e?.ToString() + "\r\n");
    }

    internal class PrintBarApp : ApplicationContext
    {
        Config cfg;
        readonly BarWindow bar;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem startupItem, diagItem, openMenu, sortItem;
        ScanDialog scanDlg;
        float lastScale = 1f;
        readonly List<MockPrinterServer> mocks = new List<MockPrinterServer>();
        CancellationTokenSource pollCts;
        readonly System.Windows.Forms.Timer topTimer;
        readonly System.Threading.Timer slotTimer;
        int slotBusy;
        PrinterStatus[] statuses = new PrinterStatus[0];
        string lastReason;
        string lastIconKey = "";
        IntPtr lastIconHandle = IntPtr.Zero;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public PrintBarApp()
        {
            cfg = Config.Load();

            menu = new ContextMenuStrip();
            diagItem = new ToolStripMenuItem("Position : …") { Enabled = false };
            menu.Items.Add(diagItem);
            menu.Items.Add(new ToolStripSeparator());
            openMenu = new ToolStripMenuItem("Ouvrir Mission Control");
            menu.Items.Add(openMenu);
            menu.Items.Add("Rechercher des machines sur le réseau…", null, (_, __) => OpenScan());
            sortItem = new ToolStripMenuItem("Machines actives en premier") { CheckOnClick = true, Checked = cfg.Sort != "manual" };
            sortItem.Click += (_, __) => { cfg.Sort = sortItem.Checked ? "priority" : "manual"; cfg.Save(); bar.SetStatuses((PrinterStatus[])statuses.Clone()); };
            menu.Items.Add(sortItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Modifier la configuration (printbar.json)", null, (_, __) => Shell(Config.FilePath));
            menu.Items.Add("Recharger la configuration", null, (_, __) => Reload());
            startupItem = new ToolStripMenuItem("Lancer au démarrage de Windows") { CheckOnClick = true, Checked = IsStartup() };
            startupItem.Click += (_, __) => SetStartup(startupItem.Checked);
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quitter", null, (_, __) => Quit());
            BuildOpenMenu();

            tray = new NotifyIcon { Visible = true, ContextMenuStrip = menu, Text = "PrintBar" };
            UpdateTray();
            tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && cfg.Printers.Count == 1) OpenPrinter(0); };

            bar = new BarWindow(cfg) { ContextMenuStrip = menu };
            bar.SegmentClicked += OpenPrinter;
            bar.OrderChanged += ApplyOrder;
            bar.Show();

            topTimer = new System.Windows.Forms.Timer { Interval = 500 };
            topTimer.Tick += (_, __) => bar.KeepOnTop();
            topTimer.Start();

            slotTimer = new System.Threading.Timer(_ => RefreshSlot(), null, 0, 1000);

            StartSources();
        }

        void BuildOpenMenu()
        {
            openMenu.DropDownItems.Clear();
            for (int i = 0; i < cfg.Printers.Count; i++)
            {
                int k = i;
                openMenu.DropDownItems.Add(cfg.Printers[i].Label(null), null, (_, __) => OpenPrinter(k));
            }
        }

        void RefreshSlot()
        {
            if (Interlocked.Exchange(ref slotBusy, 1) == 1) return;
            try
            {
                var s = TaskbarLocator.Locate();
                if (!bar.IsDisposed) bar.BeginInvoke(new Action(() =>
                {
                    bar.SetSlot(s);
                    if (s.Visible) lastScale = s.Scale;
                    string r = s.Visible ? $"Position : OK ({s.Slot.Width} px dispo, échelle {s.Scale * 100:0} %)" : "Masquée : " + s.Reason;
                    diagItem.Text = r;
                    if (r != lastReason && !r.StartsWith("Position : OK")) Program.Info(r);
                    lastReason = r;
                }));
            }
            catch { }
            finally { Interlocked.Exchange(ref slotBusy, 0); }
        }

        void StartSources(PrinterStatus[] keep = null)
        {
            pollCts?.Cancel();
            foreach (var m in mocks) m.Dispose();
            mocks.Clear();

            var printers = cfg.Printers.ToArray();
            statuses = new PrinterStatus[printers.Length];
            if (keep != null) Array.Copy(keep, statuses, Math.Min(keep.Length, statuses.Length));
            pollCts = new CancellationTokenSource();
            var ct = pollCts.Token;
            int period = Math.Max(500, cfg.PollMs);

            for (int i = 0; i < printers.Length; i++)
            {
                var pc = printers[i];
                int idx = i;
                if (pc.Mode == "mock")
                {
                    try { mocks.Add(new MockPrinterServer(new Uri(pc.Url).Port, cfg.MockSpeed, i * 95)); }
                    catch (Exception e) { Program.Info($"Simulateur {pc.Label(null)} : {e.Message}"); }
                }
                IPrinterClient client = pc.Mode == "cosmos" ? new CosmosClient(pc) : (IPrinterClient)new MoonrakerClient(pc);
                Task.Run(async () =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var s = await client.FetchAsync(ct);
                        if (ct.IsCancellationRequested) break;
                        try { bar.BeginInvoke(new Action(() => OnStatus(idx, s, ct))); } catch { }
                        try { await Task.Delay(period, ct); } catch { break; }
                    }
                });
            }
        }

        void OnStatus(int idx, PrinterStatus s, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || idx >= statuses.Length) return;
            var prev = statuses[idx];
            if (s.State == PState.Offline && (prev == null || prev.State != PState.Offline || prev.Message != s.Message))
                Program.Info($"{cfg.Printers[idx].Url} hors ligne : {s.Message}");
            else if (s.State != PState.Offline && prev != null && prev.State == PState.Offline)
                Program.Info($"{cfg.Printers[idx].Url} de nouveau joignable");
            if (cfg.Notify && prev != null) Notify(cfg.Printers[idx], prev, s);
            statuses[idx] = s;
            if (idx < openMenu.DropDownItems.Count) openMenu.DropDownItems[idx].Text = cfg.Printers[idx].Label(s);
            bar.SetStatuses((PrinterStatus[])statuses.Clone());
            UpdateTray();
        }

        void Notify(PrinterCfg pc, PrinterStatus a, PrinterStatus b)
        {
            if (a.State == b.State) return;
            string name = Fmt.Name(b.FileName), who = pc.Label(b);
            switch (b.State)
            {
                case PState.Complete when a.Active:
                    tray.ShowBalloonTip(8000, $"{who} : impression terminée ✓", $"{name}\nDurée : {Fmt.Dur(b.Elapsed)}", ToolTipIcon.Info); break;
                case PState.Paused when a.State == PState.Printing:
                    tray.ShowBalloonTip(8000, $"{who} : impression en pause", $"{name} — {b.Progress * 100:0} %", ToolTipIcon.Warning); break;
                case PState.Error:
                    tray.ShowBalloonTip(8000, $"{who} : erreur", string.IsNullOrEmpty(b.Message) ? name : b.Message, ToolTipIcon.Error); break;
                case PState.Cancelled when a.Active:
                    tray.ShowBalloonTip(8000, $"{who} : impression annulée", name, ToolTipIcon.Warning); break;
                case PState.Offline when a.Active:
                    tray.ShowBalloonTip(8000, $"{who} injoignable", "Plus de réponse de l'API pendant l'impression.", ToolTipIcon.Warning); break;
            }
        }

        // icône de notification : anneau de la machine la plus « intéressante »
        void UpdateTray()
        {
            PrinterStatus focus = null;
            foreach (var pick in new Func<PrinterStatus, bool>[] { x => x.Active, x => x.State == PState.Error, x => x.State == PState.Complete, x => x.State == PState.Idle })
            {
                focus = statuses.FirstOrDefault(x => x != null && pick(x));
                if (focus != null) break;
            }
            focus = focus ?? new PrinterStatus();

            // texte (63 caractères max sous .NET Framework)
            var parts = new List<string>();
            for (int i = 0; i < cfg.Printers.Count && i < statuses.Length; i++)
                parts.Add(BarWindow.ShortText(cfg.Printers[i], statuses[i] ?? new PrinterStatus()));
            string t = parts.Count > 0 ? string.Join(" · ", parts) : "PrintBar";
            if (cfg.Printers.Count > 2)
            {
                var all = Enumerable.Range(0, cfg.Printers.Count).Select(i => i < statuses.Length && statuses[i] != null ? statuses[i] : new PrinterStatus()).ToList();
                var bits = new List<string>();
                int a = all.Count(x => x.Active), c = all.Count(x => x.State == PState.Complete), e = all.Count(x => x.State == PState.Error),
                    i0 = all.Count(x => x.State == PState.Idle), o = all.Count(x => x.State == PState.Offline);
                if (a > 0) bits.Add($"{a} en impression");
                if (e > 0) bits.Add($"{e} en erreur");
                if (c > 0) bits.Add($"{c} terminée{(c > 1 ? "s" : "")}");
                if (i0 > 0) bits.Add($"{i0} prête{(i0 > 1 ? "s" : "")}");
                if (o > 0) bits.Add($"{o} hors ligne");
                t = string.Join(" · ", bits);
            }
            tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t;

            int pct = focus.Active ? (int)(focus.Progress * 100) : -1;
            string key = focus.State + ":" + pct;
            if (key == lastIconKey) return;
            lastIconKey = key;

            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                Color acc = Theme.Accent(focus, false);
                if (focus.State == PState.Idle || focus.State == PState.Offline) acc = Color.FromArgb(0x9A, 0x9A, 0x9A);
                using var track = new Pen(Color.FromArgb(110, 128, 128, 128), 6);
                g.DrawEllipse(track, 4, 4, 24, 24);
                float sweep = focus.State == PState.Complete ? 360 : pct > 0 ? 360f * pct / 100f : 0;
                if (sweep > 0) { using var p = new Pen(acc, 6) { StartCap = LineCap.Round, EndCap = LineCap.Round }; g.DrawArc(p, 4, 4, 24, 24, -90, sweep); }
                if (focus.State == PState.Idle || focus.State == PState.Offline) { using var b = new SolidBrush(acc); g.FillEllipse(b, 12, 12, 8, 8); }
            }
            IntPtr h = bmp.GetHicon();
            var old = tray.Icon;
            tray.Icon = Icon.FromHandle(h);
            old?.Dispose();
            if (lastIconHandle != IntPtr.Zero) Native.DestroyIcon(lastIconHandle);
            lastIconHandle = h;
        }

        void OpenPrinter(int i)
        {
            if (i >= 0 && i < cfg.Printers.Count) Shell(cfg.Printers[i].ResolvedClickUrl);
        }

        static void Shell(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception e) { Program.Info("Ouverture impossible : " + target + " — " + e.Message); }
        }

        /// Glisser-déposer : nouvel ordre (indices actuels), passe en tri manuel et l'enregistre.
        void ApplyOrder(List<int> order)
        {
            if (order == null || order.Count != cfg.Printers.Count) return;
            var printers = order.Select(i => cfg.Printers[i]).ToList();
            var st = order.Select(i => i < statuses.Length ? statuses[i] : null).ToArray();
            cfg.Printers = printers;
            cfg.Sort = "manual";
            sortItem.Checked = false;
            cfg.Save();
            BuildOpenMenu();
            StartSources(st);                       // les fils d'interrogation suivent les nouveaux indices
            bar.SetStatuses((PrinterStatus[])statuses.Clone());
            UpdateTray();
        }

        void OpenScan()
        {
            if (scanDlg != null && !scanDlg.IsDisposed) { scanDlg.Activate(); return; }
            scanDlg = new ScanDialog(cfg, lastScale);
            scanDlg.FormClosed += (_, __) =>
            {
                var dlg = scanDlg; scanDlg = null;
                if (dlg.DialogResult != DialogResult.OK || dlg.Selected.Count == 0) return;
                foreach (var m in dlg.Selected)
                    cfg.Printers.Add(new PrinterCfg { Name = "", Mode = "cosmos", Url = "http://" + m.Ip });
                cfg.Save();
                BuildOpenMenu();
                StartSources((PrinterStatus[])statuses.Clone());
                UpdateTray();
                tray.ShowBalloonTip(3000, "PrintBar", $"{dlg.Selected.Count} machine(s) ajoutée(s) — {cfg.Printers.Count} au total", ToolTipIcon.Info);
            };
            scanDlg.Show();
        }

        void Reload()
        {
            cfg = Config.Load();
            bar.SetConfig(cfg);
            sortItem.Checked = cfg.Sort != "manual";
            BuildOpenMenu();
            lastIconKey = "";
            StartSources();
            UpdateTray();
            tray.ShowBalloonTip(2500, "PrintBar", $"Configuration rechargée : {cfg.Printers.Count} machine(s)", ToolTipIcon.Info);
        }

        static bool IsStartup()
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("PrintBar") != null;
        }

        static void SetStartup(bool on)
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue("PrintBar", $"\"{System.Windows.Forms.Application.ExecutablePath}\"");
            else k.DeleteValue("PrintBar", false);
        }

        void Quit()
        {
            pollCts?.Cancel();
            slotTimer.Dispose();
            topTimer.Stop();
            foreach (var m in mocks) m.Dispose();
            tray.Visible = false;
            tray.Dispose();
            bar.Close();
            ExitThread();
        }
    }
}
