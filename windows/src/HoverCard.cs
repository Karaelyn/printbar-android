using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace PrintBar
{
    /// Carte de détail affichée au-dessus de la barre des tâches quand on survole une machine.
    /// Transparente aux clics (WS_EX_TRANSPARENT) : elle ne gêne jamais la souris.
    public class HoverCard : Form
    {
        bool shown;
        const int WS_EX_TRANSPARENT = 0x20;

        public HoverCard()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = new Rectangle(-32000, -32000, 1, 1);
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
                return cp;
            }
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        public void HideCard()
        {
            if (!shown || !IsHandleCreated) return;
            shown = false;
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        }

        public void ShowFor(PrinterCfg pc, PrinterStatus st, Rectangle segScreen, SlotInfo slot)
        {
            if (!IsHandleCreated) { CreateHandle(); }
            float s = slot.Scale;
            bool light = slot.LightTheme;
            int w = (int)(320 * s), h = (int)(Lines(st) * 21 * s + 128 * s);

            int x = segScreen.Left + segScreen.Width / 2 - w / 2;
            int y = slot.TaskbarRect.Top - h - (int)(10 * s);
            var screen = Screen.FromRectangle(slot.TaskbarRect).Bounds;
            x = Math.Max(screen.Left + (int)(8 * s), Math.Min(x, screen.Right - w - (int)(8 * s)));

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var g = Theme.Prepare(bmp))
                {
                    g.Clear(Color.Transparent);
                    Draw(g, w, h, s, light, pc, st);
                }
                Theme.ApplyBitmap(Handle, bmp, x, y);
            }
            if (!shown)
            {
                shown = true;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
        }

        static int Lines(PrinterStatus st)
        {
            int n = 3; // machine + fichier + températures
            if (st.ChamberTemp.HasValue && st.State != PState.Offline) n += 1;
            if (!string.IsNullOrEmpty(st.Firmware)) n += 1;
            if (st.Active) n += 2;
            else if (st.State == PState.Complete) n += 1;
            if (!string.IsNullOrEmpty(st.Message) && (st.State == PState.Error || st.State == PState.Offline)) n += 1;
            return n;
        }

        static void Draw(Graphics g, int w, int h, float s, bool light, PrinterCfg pc, PrinterStatus st)
        {
            var bg = light ? Color.FromArgb(250, 0xF9, 0xF9, 0xF9) : Color.FromArgb(250, 0x2B, 0x2B, 0x2E);
            var border = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(45, 255, 255, 255);
            Color fg = Theme.Fg(light), fg2 = Theme.Fg2(light), acc = Theme.Accent(st, light);

            var rr = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
            using (var p = Theme.Round(rr, 8 * s)) using (var b = new SolidBrush(bg)) g.FillPath(b, p);
            using (var p = Theme.Round(rr, 8 * s)) using (var pen = new Pen(border, 1)) g.DrawPath(pen, p);

            float pad = 16 * s, x = pad, cw = w - 2 * pad, y = 14 * s;
            using var fTitle = new Font(Theme.FontName, 15f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fState = new Font(Theme.FontName, 12.5f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fBig = new Font(Theme.FontName, 22f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fTxt = new Font(Theme.FontName, 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            using var bFg = new SolidBrush(fg); using var bFg2 = new SolidBrush(fg2); using var bAcc = new SolidBrush(acc);

            // titre : nom + état
            string state = Fmt.StateText(st);
            float sw = g.MeasureString(state, fState).Width;
            g.DrawString(pc.Label(st), fTitle, bFg, new RectangleF(x, y, cw - sw - 8 * s, 22 * s), Theme.Left());
            // pastille d'état
            float dot = 8 * s;
            g.FillEllipse(bAcc, x + cw - sw - dot - 4 * s, y + 11 * s - dot / 2, dot, dot);
            g.DrawString(state, fState, bAcc, new RectangleF(x, y, cw, 22 * s), Theme.Right());
            y += 30 * s;

            // gros pourcentage + barre
            double prog = st.State == PState.Complete ? 1 : st.Progress;
            bool dim = st.State == PState.Idle || st.State == PState.Offline;
            string pct = dim ? "—" : $"{prog * 100:0.0} %";
            g.DrawString(pct, fBig, st.Active ? bFg : bAcc, new RectangleF(x, y, cw, 30 * s), Theme.Left());
            if (st.TotalLayers > 0 && st.Layer > 0 && !dim)
                g.DrawString($"couche {st.Layer} / {st.TotalLayers}", fTxt, bFg2, new RectangleF(x, y + 4 * s, cw, 30 * s), Theme.Right());
            y += 34 * s;
            Theme.ProgressBar(g, new RectangleF(x, y, cw, 6 * s), prog, Theme.Track(light), acc, !dim);
            y += 16 * s;

            void Row(string label, string value)
            {
                g.DrawString(label, fTxt, bFg2, new RectangleF(x, y, cw, 20 * s), Theme.Left());
                g.DrawString(value, fTxt, bFg, new RectangleF(x + 90 * s, y, cw - 90 * s, 20 * s), Theme.Left());
                y += 21 * s;
            }

            if (!string.IsNullOrEmpty(st.Firmware)) Row("Logiciel", st.Firmware);
            if (!string.IsNullOrEmpty(st.Serial) || !string.IsNullOrEmpty(st.Model))
                Row("Machine", string.Join("  ·  ", new[] { st.Model, string.IsNullOrEmpty(st.Serial) ? "" : "SN " + st.Serial, string.IsNullOrWhiteSpace(pc.Name) ? "" : pc.Host }.Where(z => !string.IsNullOrEmpty(z))));
            else Row("Adresse", pc.Host);
            Row("Fichier", string.IsNullOrEmpty(st.FileName) ? "—" : Fmt.Name(st.FileName));
            if (st.Active)
            {
                Row("Écoulé", Fmt.Dur(st.Elapsed));
                Row("Restant", st.Remaining.HasValue ? $"{Fmt.Dur(st.Remaining.Value)}  ·  fin vers {DateTime.Now + st.Remaining.Value:HH:mm}" : "—");
            }
            else if (st.State == PState.Complete) Row("Durée", Fmt.Dur(st.Elapsed));

            string temps = st.State == PState.Offline ? "—" :
                $"buse {st.ExtTemp:0}{(st.ExtTarget > 0 ? $"/{st.ExtTarget:0}" : "")}°  ·  plateau {st.BedTemp:0}{(st.BedTarget > 0 ? $"/{st.BedTarget:0}" : "")}°";
            Row("Temp.", temps);
            if (st.ChamberTemp.HasValue && st.State != PState.Offline) Row("Caisson", $"{st.ChamberTemp:0}°");
            if (!string.IsNullOrEmpty(st.Message) && (st.State == PState.Error || st.State == PState.Offline))
                Row("Info", st.Message);

            // pied : action au clic
            using var fFoot = new Font(Theme.FontName, 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString("Clic : ouvrir Mission Control", fFoot, bFg2, new RectangleF(x, h - 24 * s, cw, 16 * s), Theme.Left());
        }
    }
}
