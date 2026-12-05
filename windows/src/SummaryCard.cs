using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace PrintBar
{
    /// Carte récapitulative de toutes les machines (survol de l'indicateur « +N »).
    /// Cliquable : un clic sur une ligne ouvre la page Mission Control de la machine.
    public class SummaryCard : Form
    {
        public event Action<int> RowClicked;
        public bool IsShown { get; private set; }
        public Rectangle Rect { get; private set; }

        Config cfg;
        List<(int index, PrinterStatus st)> rows = new List<(int, PrinterStatus)>();
        SlotInfo slot;
        Rectangle anchor;
        int hoverRow = -1;
        float rowH, headH, s;

        public SummaryCard()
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
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        public void HideCard()
        {
            if (!IsShown || !IsHandleCreated) return;
            IsShown = false; hoverRow = -1;
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        }

        public void ShowFor(Config cfg, List<(int, PrinterStatus)> rows, Rectangle anchorScreen, SlotInfo slot)
        {
            this.cfg = cfg; this.rows = rows; this.slot = slot; anchor = anchorScreen;
            Render();
            if (!IsShown)
            {
                IsShown = true;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
        }

        public void TrackMouse(Point screen)
        {
            int r = RowAt(screen);
            if (r != hoverRow) { hoverRow = r; Render(); }
        }

        int RowAt(Point screen)
        {
            if (!Rect.Contains(screen)) return -1;
            float y = screen.Y - Rect.Y - headH;
            if (y < 0) return -1;
            int r = (int)(y / rowH);
            return r < rows.Count ? r : -1;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            int r = RowAt(new Point(Rect.X + e.X, Rect.Y + e.Y));
            if (r >= 0) RowClicked?.Invoke(rows[r].index);
        }

        void Render()
        {
            if (!IsHandleCreated) CreateHandle();
            if (slot == null || cfg == null) return;
            s = slot.Scale;
            bool light = slot.LightTheme;
            rowH = 40 * s; headH = 40 * s;
            var screen = Screen.FromRectangle(slot.TaskbarRect).Bounds;
            int maxRows = Math.Max(1, (int)((slot.TaskbarRect.Top - screen.Top - 80 * s - headH) / rowH));
            if (rows.Count > maxRows) rows = rows.GetRange(0, maxRows);

            int w = (int)(340 * s);
            int h = (int)(headH + rows.Count * rowH + 30 * s);
            int x = anchor.Left + anchor.Width / 2 - w / 2;
            x = Math.Max(screen.Left + (int)(8 * s), Math.Min(x, screen.Right - w - (int)(8 * s)));
            int y = slot.TaskbarRect.Top - h - (int)(4 * s);

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var g = Theme.Prepare(bmp))
                {
                    g.Clear(Color.Transparent);
                    Draw(g, w, h, light);
                }
                Theme.ApplyBitmap(Handle, bmp, x, y);
            }
            Rect = new Rectangle(x, y, w, h);
        }

        void Draw(Graphics g, int w, int h, bool light)
        {
            var bg = light ? Color.FromArgb(250, 0xF9, 0xF9, 0xF9) : Color.FromArgb(250, 0x2B, 0x2B, 0x2E);
            var border = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(45, 255, 255, 255);
            var hover = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
            Color fg = Theme.Fg(light), fg2 = Theme.Fg2(light);

            var rr = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
            using (var p = Theme.Round(rr, 8 * s)) using (var b = new SolidBrush(bg)) g.FillPath(b, p);
            using (var p = Theme.Round(rr, 8 * s)) using (var pen = new Pen(border, 1)) g.DrawPath(pen, p);

            float pad = 14 * s, cw = w - 2 * pad;
            using var fTitle = new Font(Theme.FontName, 14f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fName = new Font(Theme.FontName, 12.5f * s, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fTxt = new Font(Theme.FontName, 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            using var bFg = new SolidBrush(fg); using var bFg2 = new SolidBrush(fg2);

            int printing = 0;
            foreach (var (_, st) in rows) if (st.Active) printing++;
            g.DrawString($"{cfg.Printers.Count} machines", fTitle, bFg, new RectangleF(pad, 10 * s, cw, 22 * s), Theme.Left());
            g.DrawString(printing > 0 ? $"{printing} en impression" : "aucune impression", fTxt, bFg2, new RectangleF(pad, 10 * s, cw, 22 * s), Theme.Right());

            for (int r = 0; r < rows.Count; r++)
            {
                var (i, st) = rows[r];
                var pc = cfg.Printers[i];
                float y = headH + r * rowH;
                if (r == hoverRow)
                    using (var p = Theme.Round(new RectangleF(4 * s, y, w - 8 * s, rowH), 5 * s)) using (var b = new SolidBrush(hover)) g.FillPath(b, p);

                Color acc = Theme.Accent(st, light);
                bool dim = st.State == PState.Idle || st.State == PState.Offline;
                float dot = 8 * s;
                using (var b = new SolidBrush(acc)) g.FillEllipse(b, pad, y + 9 * s, dot, dot);

                string right = st.State switch
                {
                    PState.Printing when st.IsHeating => "chauffe",
                    PState.Printing => $"{st.Progress * 100:0} %" + (st.Remaining.HasValue ? $"  ·  fin {DateTime.Now + st.Remaining.Value:HH:mm}" : ""),
                    PState.Paused => $"pause {st.Progress * 100:0} %",
                    _ => Fmt.StateText(st).ToLowerInvariant(),
                };
                float rw = g.MeasureString(right, fTxt).Width;
                float nx = pad + dot + 8 * s;
                g.DrawString(pc.Label(st), fName, dim ? bFg2 : bFg, new RectangleF(nx, y + 3 * s, cw - (nx - pad) - rw - 6 * s, 18 * s), Theme.Left());
                using (var b = new SolidBrush(st.Active || dim ? fg2 : acc))
                    g.DrawString(right, fTxt, b, new RectangleF(pad, y + 3 * s, cw, 18 * s), Theme.Right());
                Theme.ProgressBar(g, new RectangleF(nx, y + 25 * s, cw - (nx - pad), 4 * s),
                    st.State == PState.Complete ? 1 : st.Progress, Theme.Track(light), acc, !dim);
            }

            using var fFoot = new Font(Theme.FontName, 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString("Clic sur une machine : Mission Control  ·  Échap : fermer", fFoot, bFg2, new RectangleF(pad, h - 24 * s, cw, 16 * s), Theme.Left());
        }
    }
}
