using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace PrintBar
{
    /// Couleurs, polices et primitives communes à la barre et à la carte de survol.
    internal static class Theme
    {
        public static readonly string FontName = PickFont();
        static string PickFont()
        {
            foreach (var n in new[] { "Segoe UI Variable Text", "Segoe UI" })
                using (var f = new Font(n, 10)) if (f.Name == n) return n;
            return SystemFonts.MessageBoxFont.Name;
        }

        public static Color Fg(bool light) => light ? Color.FromArgb(0xE4, 0, 0, 0) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        public static Color Fg2(bool light) => light ? Color.FromArgb(0x9E, 0, 0, 0) : Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF);
        public static Color Track(bool light) => light ? Color.FromArgb(0x26, 0, 0, 0) : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);

        public static Color Accent(PrinterStatus s, bool light) => s.State switch
        {
            PState.Printing => s.IsHeating ? (light ? Color.FromArgb(0xC4, 0x5C, 0x00) : Color.FromArgb(0xFF, 0x9F, 0x43))
                                           : (light ? Color.FromArgb(0x00, 0x67, 0xC0) : Color.FromArgb(0x4C, 0xC2, 0xFF)),
            PState.Paused => light ? Color.FromArgb(0x9D, 0x5D, 0x00) : Color.FromArgb(0xFF, 0xB9, 0x00),
            PState.Complete => light ? Color.FromArgb(0x0F, 0x7B, 0x0F) : Color.FromArgb(0x6C, 0xCB, 0x5F),
            PState.Error or PState.Cancelled => light ? Color.FromArgb(0xC4, 0x2B, 0x1C) : Color.FromArgb(0xFF, 0x99, 0xA4),
            _ => light ? Color.FromArgb(0x80, 0, 0, 0) : Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF),
        };

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void ProgressBar(Graphics g, RectangleF r, double prog, Color track, Color fill, bool showFill)
        {
            float rad = r.Height / 2;
            using (var p = Round(r, rad)) using (var b = new SolidBrush(track)) g.FillPath(b, p);
            if (showFill && prog > 0)
            {
                var f = new RectangleF(r.X, r.Y, Math.Max(r.Height, (float)(r.Width * Math.Min(1, prog))), r.Height);
                using var p = Round(f, rad); using var b = new SolidBrush(fill);
                g.FillPath(b, p);
            }
        }

        public static Graphics Prepare(Bitmap bmp)
        {
            var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            return g;
        }

        public static StringFormat Left() => new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
        public static StringFormat Right() => new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };

        /// Applique un bitmap 32 bits avec alpha à une fenêtre WS_EX_LAYERED (déplace/redimensionne aussi).
        public static void ApplyBitmap(IntPtr hwnd, Bitmap bmp, int x, int y)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr hb = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(mem, hb);
            try
            {
                var size = new Native.SIZE(bmp.Width, bmp.Height);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(x, y);
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(hwnd, screen, ref dst, ref size, mem, ref src, 0, ref blend, Native.ULW_ALPHA);
            }
            finally
            {
                Native.SelectObject(mem, old);
                Native.DeleteObject(hb);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    /// Fenêtre transparente posée sur la barre des tâches (possédée par elle), un segment par machine.
    public class BarWindow : Form
    {
        Config cfg;
        PrinterStatus[] statuses = new PrinterStatus[0];
        SlotInfo slot;
        bool shown;
        IntPtr ownerSet = IntPtr.Zero;
        Rectangle bounds;                                   // écran, pixels physiques
        readonly List<(int index, Rectangle rect)> segs = new List<(int, Rectangle)>(); // coordonnées client
        readonly HoverCard card = new HoverCard();
        readonly SummaryCard summary = new SummaryCard();
        readonly Timer hoverTimer = new Timer { Interval = 150 };
        int hoverIndex = -1;

        public event Action<int> SegmentClicked;
        /// Nouvel ordre complet (indices de cfg.Printers) après un glisser-déposer.
        public event Action<List<int>> OrderChanged;

        // glisser-déposer
        int pressIdx = -1, dropK = -1;
        Point pressPt;
        bool dragging, suppressClick;

        public BarWindow(Config cfg)
        {
            this.cfg = cfg;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = new Rectangle(-32000, -32000, 1, 1);
            Text = "PrintBar";
            hoverTimer.Tick += (_, __) => CheckHover();
            summary.RowClicked += i => { Unpin(); SegmentClicked?.Invoke(i); };
            hoverTimer.Start();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        public void SetConfig(Config c) { cfg = c; statuses = new PrinterStatus[0]; Unpin(); Redraw(); }

        public void SetStatuses(PrinterStatus[] s)
        {
            statuses = s; Redraw();
            if (pinned && BadgeScreen().IsEmpty) { Unpin(); return; }   // plus de « +N » : plus de liste
            RefreshCard();
        }

        public void SetSlot(SlotInfo s)
        {
            slot = s;
            if (s.Taskbar != IntPtr.Zero && s.Taskbar != ownerSet && IsHandleCreated)
            {
                Native.SetWindowLongPtr(Handle, Native.GWLP_HWNDPARENT, s.Taskbar);
                ownerSet = s.Taskbar;
            }
            Redraw();
        }

        public void KeepOnTop()
        {
            if (shown && IsHandleCreated)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        bool Hidden(PrinterStatus s) => cfg.Idle == "hide" && (s.State == PState.Idle || s.State == PState.Offline);

        void SetShown(bool v)
        {
            if (v == shown || !IsHandleCreated) return;
            shown = v;
            if (!v) HideCard();
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE |
                (v ? Native.SWP_SHOWWINDOW : Native.SWP_HIDEWINDOW));
        }

        public const int Badge = -2;                       // index spécial : indicateur « +N »
        bool compact;
        List<int> overflow = new List<int>();

        PrinterStatus St(int i) => i < statuses.Length && statuses[i] != null ? statuses[i] : new PrinterStatus();

        /// Rang d'affichage : machines actives d'abord, puis erreurs, fins récentes, repos, hors ligne.
        static int Rank(PrinterStatus s) => s.State switch
        {
            PState.Printing or PState.Paused => 0,
            PState.Error => 1,
            PState.Complete or PState.Cancelled => 2,
            PState.Idle => 3,
            _ => 4,
        };

        public List<int> Ordered()
        {
            var idx = new List<int>();
            for (int i = 0; i < cfg.Printers.Count; i++) idx.Add(i);
            if (cfg.Sort == "manual") return idx;
            return idx.OrderBy(i => Rank(St(i))).ThenBy(i => i).ToList();
        }

        void Redraw()
        {
            if (!IsHandleCreated) return;
            var bmp = Build(out int x, out int y);
            if (bmp == null) { SetShown(false); return; }
            int w = bmp.Width, h = bmp.Height;     // lus AVANT la libération du bitmap
            using (bmp) Theme.ApplyBitmap(Handle, bmp, x, y);
            bounds = new Rectangle(x, y, w, h);
            SetShown(true);
        }

        /// Calcule la disposition (segments, mode compact, « +N ») et dessine la barre. null = rien à afficher.
        internal Bitmap Build(out int x, out int y)
        {
            x = y = 0;
            var visible = Ordered().Where(i => !Hidden(St(i))).ToList();
            if (slot == null || !slot.Visible || visible.Count == 0) return null;

            float s = slot.Scale;
            int avail = slot.Slot.Width;
            int n = visible.Count;
            string mode = (cfg.Compact ?? "auto").ToLowerInvariant();

            // mode normal
            int gap = (int)(10 * s), minW = (int)(78 * s), maxW = (int)(Math.Max(80, cfg.PrinterWidth) * s);
            // mode compact
            int cW = (int)(38 * s), cGap = (int)(4 * s);
            int badgeW = (int)(34 * s);

            bool fitsFull = n * minW + (n - 1) * gap <= avail;
            compact = mode == "always" || (mode == "auto" && !fitsFull);

            int segW, sg, shownN;
            if (!compact)
            {
                sg = gap; segW = minW; shownN = n;
                if (!fitsFull)
                    while (shownN > 1 && shownN * minW + shownN * gap + badgeW > avail) shownN--;
                int room = avail - (shownN - 1) * gap - (shownN < n ? gap + badgeW : 0);
                segW = Math.Max(minW, Math.Min(maxW, room / shownN));
            }
            else
            {
                sg = cGap; segW = cW; shownN = n;
                if (n * cW + (n - 1) * cGap > avail)
                {
                    shownN = 1;
                    while ((shownN + 1) * cW + (shownN + 1) * cGap + badgeW <= avail) shownN++;
                }
            }
            overflow = visible.Skip(shownN).ToList();
            bool badge = overflow.Count > 0;

            int w = shownN * segW + (shownN - 1) * sg + (badge ? sg + badgeW : 0);
            int h = slot.Slot.Height;
            x = slot.Slot.Right - w;
            y = slot.Slot.Top;

            segs.Clear();
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            {
                using (var g = Theme.Prepare(bmp))
                {
                    g.Clear(Color.FromArgb(1, 0, 0, 0)); // alpha minimal : capte la souris partout
                    for (int k = 0; k < shownN; k++)
                    {
                        int i = visible[k];
                        var r = new Rectangle(k * (segW + sg), 0, segW, h);
                        segs.Add((i, r));
                        if (compact) DrawCompact(g, r, cfg.Printers[i], St(i), s, slot.LightTheme);
                        else DrawSegment(g, r, cfg.Printers[i], St(i), s, slot.LightTheme, k == 0 ? 0 : gap);
                    }
                    if (badge)
                    {
                        var r = new Rectangle(w - badgeW, 0, badgeW, h);
                        segs.Add((Badge, r));
                        DrawBadge(g, r, s, slot.LightTheme);
                    }
                    if (dragging) DrawDrag(g, s, sg, slot.LightTheme);
                }
            }
            return bmp;
        }

        List<int> ShownIdx() => segs.Where(z => z.index >= 0).Select(z => z.index).ToList();

        void DrawDrag(Graphics g, float s, int sg, bool light)
        {
            var shownSegs = segs.Where(z => z.index >= 0).ToList();
            // machine déplacée : estompée
            foreach (var (i, r) in shownSegs)
                if (i == pressIdx)
                    using (var b = new SolidBrush(light ? Color.FromArgb(150, 0xEE, 0xEE, 0xEE) : Color.FromArgb(150, 0x1C, 0x1C, 0x1C)))
                        g.FillRectangle(b, r);
            if (dropK < 0 || shownSegs.Count == 0) return;
            float mx = dropK < shownSegs.Count ? shownSegs[dropK].rect.Left - sg / 2f : shownSegs[shownSegs.Count - 1].rect.Right + sg / 2f;
            mx = Math.Max(1.5f * s, mx);
            var acc = Theme.Accent(new PrinterStatus { State = PState.Printing }, light);
            using (var p = Theme.Round(new RectangleF(mx - 1.5f * s, 6 * s, 3 * s, slot.Slot.Height - 12 * s), 1.5f * s))
            using (var b = new SolidBrush(acc)) g.FillPath(b, p);
        }

        int DropAt(int clientX)
        {
            var shownSegs = segs.Where(z => z.index >= 0).ToList();
            int k = 0;
            foreach (var (_, r) in shownSegs) if (clientX > r.Left + r.Width / 2) k++;
            return k;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int i = SegmentAt(e.Location);
            suppressClick = false;
            if (i >= 0) { pressIdx = i; pressPt = e.Location; Capture = true; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (pressIdx < 0) return;
            if (!dragging)
            {
                if (Math.Abs(e.X - pressPt.X) < 6 * (slot?.Scale ?? 1)) return;
                if (pinned) Unpin();
                dragging = true; suppressClick = true; HideCard();   // WinForms envoie le clic AVANT MouseUp
            }
            int k = DropAt(e.X);
            if (k != dropK) { dropK = k; Redraw(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            Capture = false;
            if (dragging)
            {
                var order = ComputeOrder(pressIdx, DropAt(e.X));
                EndDrag();
                if (order != null) OrderChanged?.Invoke(order);
            }
            pressIdx = -1;
        }

        void EndDrag() { dragging = false; pressIdx = -1; dropK = -1; Capture = false; Redraw(); }

        /// Ordre complet après déplacement de « from » à la position k parmi les machines affichées (null = inchangé).
        List<int> ComputeOrder(int from, int k)
        {
            var shown = ShownIdx();
            var D = Ordered();
            if (shown.Count == 0 || !D.Contains(from)) return null;
            int anchorBefore = k < shown.Count ? shown[k] : -1;
            int anchorAfter = k >= shown.Count ? shown[shown.Count - 1] : -1;
            if (anchorBefore == from || anchorAfter == from) return null;
            var before = D.ToList();
            D.Remove(from);
            int pos = anchorBefore >= 0 ? D.IndexOf(anchorBefore) : D.IndexOf(anchorAfter) + 1;
            D.Insert(pos, from);
            return D.SequenceEqual(before) && cfg.Sort == "manual" ? null : D;
        }

        /// Petit libellé pour le mode compact : nom, sinon fin du SN, sinon dernier octet de l'IP.
        static string ShortLabel(PrinterCfg pc, PrinterStatus st)
        {
            if (!string.IsNullOrWhiteSpace(pc.Name)) return pc.Name;
            string sn = PrinterCfg.SnTail(st.Serial);
            if (sn.Length > 0) return sn;
            string host = pc.Host; int d = host.LastIndexOf('.');
            return d >= 0 ? host.Substring(d) : host;
        }

        void DrawCompact(Graphics g, Rectangle r, PrinterCfg pc, PrinterStatus st, float s, bool light)
        {
            Color fg = Theme.Fg(light), fg2 = Theme.Fg2(light), acc = Theme.Accent(st, light);
            bool dim = st.State == PState.Idle || st.State == PState.Offline;
            float d = 26 * s, th = 3.5f * s, lblH = 12 * s, gapV = 2 * s;
            float top = r.Y + (r.Height - (d + gapV + lblH)) / 2f;
            var ring = new RectangleF(r.X + (r.Width - d) / 2f + th / 2, top + th / 2, d - th, d - th);
            using (var p = new Pen(Theme.Track(light), th)) g.DrawEllipse(p, ring);
            double prog = st.State == PState.Complete ? 1 : st.Progress;
            if (!dim && prog > 0)
                using (var p = new Pen(acc, th) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(p, ring, -90, (float)(360 * Math.Min(1, prog)));

            string inner = st.State switch
            {
                PState.Printing => st.IsHeating ? "°" : $"{st.Progress * 100:0}",
                PState.Paused => "II",
                PState.Complete => "✓",
                PState.Cancelled => "✕",
                PState.Error => "!",
                PState.Idle => "·",
                _ => "–",
            };
            using (var f = new Font(Theme.FontName, (inner.Length >= 3 ? 8.5f : 10f) * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(st.State == PState.Printing && !st.IsHeating ? fg : (dim ? fg2 : acc)))
                g.DrawString(inner, f, b, new RectangleF(r.X, top, r.Width, d), new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });

            using (var f = new Font(Theme.FontName, 9.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(fg2))
                g.DrawString(ShortLabel(pc, st), f, b, new RectangleF(r.X - 2 * s, top + d + gapV, r.Width + 4 * s, lblH),
                    new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter });
        }

        void DrawBadge(Graphics g, Rectangle r, float s, bool light)
        {
            int active = overflow.Count(i => St(i).Active);
            var pill = new RectangleF(r.X + 2 * s, r.Y + (r.Height - 24 * s) / 2f, r.Width - 4 * s, 24 * s);
            using (var p = Theme.Round(pill, 12 * s)) using (var b = new SolidBrush(Theme.Track(light))) g.FillPath(b, p);
            if (active > 0)
            {
                var acc = Theme.Accent(new PrinterStatus { State = PState.Printing }, light);
                float dd = 6 * s;
                using var b = new SolidBrush(acc);
                g.FillEllipse(b, pill.Right - dd - 1 * s, pill.Y - 1 * s, dd, dd);
            }
            using var f = new Font(Theme.FontName, 11.5f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var bt = new SolidBrush(Theme.Fg(light));
            g.DrawString($"+{overflow.Count}", f, bt, pill, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        }

        void DrawSegment(Graphics g, Rectangle r, PrinterCfg pc, PrinterStatus st, float s, bool light, int sepGap)
        {
            Color fg = Theme.Fg(light), fg2 = Theme.Fg2(light), acc = Theme.Accent(st, light);
            bool dim = st.State == PState.Idle || st.State == PState.Offline;
            int pad = (int)(3 * s);

            if (sepGap > 0)
                using (var p = new Pen(Theme.Track(light), Math.Max(1, s)))
                    g.DrawLine(p, r.X - sepGap / 2f, r.Y + r.Height * 0.25f, r.X - sepGap / 2f, r.Y + r.Height * 0.75f);

            using var f1 = new Font(Theme.FontName, 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var f1r = new Font(Theme.FontName, 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var f2 = new Font(Theme.FontName, 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);

            float barH = 4f * s, row1H = 16 * s, gapV = 3 * s, row2H = 13 * s;
            float top = r.Y + (r.Height - (row1H + gapV + barH + gapV + row2H)) / 2f;
            float x0 = r.X + pad, wIn = r.Width - 2 * pad;

            // ligne 1 : nom de la machine (gauche) + % ou état court (droite)
            string right = st.State switch
            {
                PState.Printing => st.IsHeating ? $"{st.ExtTemp:0}°" : $"{st.Progress * 100:0} %",
                PState.Paused => $"II {st.Progress * 100:0} %",
                PState.Complete => "✓",
                PState.Cancelled => "✕",
                PState.Error => "!",
                _ => "",
            };
            float rW = right.Length > 0 ? g.MeasureString(right, f1r).Width : 0;
            using (var b = new SolidBrush(dim ? fg2 : fg))
                g.DrawString(pc.Label(st), f1, b, new RectangleF(x0, top, wIn - rW - (rW > 0 ? 6 * s : 0), row1H), Theme.Left());
            if (rW > 0)
                using (var b = new SolidBrush(st.State == PState.Printing && !st.IsHeating ? fg : acc))
                    g.DrawString(right, f1r, b, new RectangleF(x0, top, wIn, row1H), Theme.Right());

            // barre
            float by = top + row1H + gapV;
            double prog = st.State == PState.Complete ? 1 : st.Progress;
            Theme.ProgressBar(g, new RectangleF(x0, by, wIn, barH), prog, Theme.Track(light), acc, !dim);

            // ligne 2 : temps restant / état
            string l2 = st.State switch
            {
                PState.Printing when st.IsHeating => "Chauffe",
                PState.Printing => st.Remaining.HasValue ? $"reste {Fmt.Dur(st.Remaining.Value)} · fin {DateTime.Now + st.Remaining.Value:HH:mm}" : Fmt.Name(st.FileName),
                PState.Paused => "En pause" + (st.Remaining.HasValue ? $" · reste {Fmt.Dur(st.Remaining.Value)}" : ""),
                PState.Complete => $"Terminé · {Fmt.Dur(st.Elapsed)}",
                _ => Fmt.StateText(st),
            };
            using (var b = new SolidBrush(st.State is PState.Complete or PState.Error or PState.Paused or PState.Cancelled ? acc : fg2))
                g.DrawString(l2, f2, b, new RectangleF(x0, by + barH + gapV, wIn, row2H), Theme.Left());
        }

        // ---------- survol & clic ----------

        int SegmentAt(Point client)
        {
            int pad = (int)((compact ? 2 : 5) * (slot?.Scale ?? 1));
            foreach (var (i, rect) in segs)
                if (Rectangle.Inflate(rect, pad, 0).Contains(client)) return i;
            return -1;
        }

        // ---------- liste épinglée (clic sur « +N ») ----------
        bool pinned;
        IntPtr mouseHook = IntPtr.Zero;
        Native.LowLevelMouseProc hookProc;   // référence gardée : sinon le GC collecte le délégué

        Rectangle BadgeScreen()
        {
            var r = segs.Where(z => z.index == Badge).Select(z => z.rect).FirstOrDefault();
            if (!r.IsEmpty) r.Offset(bounds.X, bounds.Y);
            return r;
        }

        void Pin()
        {
            Native.GetAsyncKeyState(0x1B);   // purge un éventuel appui Échap antérieur
            pinned = true;
            hoverIndex = Badge;
            card.HideCard();
            RefreshCard();
            if (mouseHook == IntPtr.Zero)
            {
                hookProc = HookProc;
                mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, hookProc, Native.GetModuleHandle(null), 0);
            }
        }

        void Unpin()
        {
            pinned = false;
            if (mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
            HideCard();
        }

        IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && pinned)
            {
                int msg = wParam.ToInt32();
                if (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_RBUTTONDOWN || msg == Native.WM_MBUTTONDOWN)
                {
                    var info = (Native.MSLLHOOKSTRUCT)System.Runtime.InteropServices.Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                    var pt = new Point(info.pt.X, info.pt.Y);
                    // clic ailleurs que sur la liste ou sur « +N » : on ferme (le clic n'est pas bloqué)
                    if (!summary.Rect.Contains(pt) && !BadgeScreen().Contains(pt))
                        BeginInvoke(new Action(Unpin));
                }
            }
            return Native.CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }

        void CheckHover()
        {
            if (dragging)
            {
                if ((Native.GetAsyncKeyState(0x1B) & 0x8000) != 0) { suppressClick = true; EndDrag(); } // Échap : annule
                return;
            }
            if (pinned)
            {
                if (!shown || !summary.IsShown || (Native.GetAsyncKeyState(0x1B) & 0x8001) != 0) { Unpin(); return; } // Échap
                summary.TrackMouse(Cursor.Position);
                return;
            }
            if (!shown) { HideCard(); return; }
            var p = Cursor.Position;
            // la carte récapitulative reste ouverte tant que la souris est dessus
            if (summary.IsShown && hoverIndex == Badge)
            {
                var badgeRect = segs.Where(z => z.index == Badge).Select(z => z.rect).FirstOrDefault();
                badgeRect.Offset(bounds.X, bounds.Y);
                // zone carte + couloir jusqu'au badge : la carte reste ouverte
                if (summary.Rect.Contains(p) || Rectangle.Union(summary.Rect, badgeRect).Contains(p) && p.Y < bounds.Top)
                { summary.TrackMouse(p); return; }
            }
            int i = bounds.Contains(p) ? SegmentAt(new Point(p.X - bounds.X, p.Y - bounds.Y)) : -1;
            if (i == hoverIndex) return;
            hoverIndex = i;
            if (i == -1) HideCard(keepIndex: false); else RefreshCard();
        }

        void RefreshCard()
        {
            if (slot == null || hoverIndex == -1) return;
            Rectangle seg = Rectangle.Empty;
            foreach (var (i, rect) in segs) if (i == hoverIndex) seg = rect;
            if (seg.IsEmpty) { HideCard(); return; }
            seg.Offset(bounds.X, bounds.Y);
            if (hoverIndex == Badge)
            {
                card.HideCard();
                summary.ShowFor(cfg, Ordered().Select(k => (k, St(k))).ToList(), seg, slot);
                return;
            }
            if (hoverIndex >= cfg.Printers.Count) return;
            summary.HideCard();
            card.ShowFor(cfg.Printers[hoverIndex], St(hoverIndex), seg, slot);
        }

        void HideCard(bool keepIndex = false) { if (!keepIndex) hoverIndex = -1; card.HideCard(); summary.HideCard(); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            if (suppressClick) { suppressClick = false; return; }   // fin d'un glisser : pas un clic
            int i = SegmentAt(e.Location);
            if (i >= 0) SegmentClicked?.Invoke(i);
            else if (i == Badge) { if (pinned) Unpin(); else Pin(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook); hoverTimer.Dispose(); card.Dispose(); summary.Dispose(); }
            base.Dispose(disposing);
        }

        public static string ShortText(PrinterCfg pc, PrinterStatus s)
        {
            string t = s.State switch
            {
                PState.Printing => s.IsHeating ? "chauffe" : $"{s.Progress * 100:0} %",
                PState.Paused => $"pause {s.Progress * 100:0} %",
                _ => Fmt.StateText(s).ToLowerInvariant(),
            };
            return $"{pc.Label(s)} {t}";
        }
    }
}
