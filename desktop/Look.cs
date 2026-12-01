using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AppBase.Kit;

namespace ModelDepot
{
    // The colours of the look in use, as the page has them (web/js/look.js): the panel the dialogs and drawers sit on,
    // the ink, and what is mixed from the two.
    sealed class Palette
    {
        public Color Panel, Ink, Ink3, InkHover, OnInk, Rule;
        public bool Dark;

        // The grey background's two sets (catalog/looks.json "grey", the default), for a question asked before the page has
        // told the window its colours (the first start).
        static readonly string[] GreyLight = { "#d8d8d8", "#e5e5e5", "#1c1c1c" };
        static readonly string[] GreyDark = { "#222222", "#2b2b2b", "#f2f2f2" };

        // The look the page last told the window (shell.setChrome, kept by the kernel in state.json: the scheme, the
        // ground, the panel and the ink of the background and theme chosen in the settings); else the grey background
        // in the light or dark Windows is set to.
        public static Palette Of(KitJsonObject state)
        {
            KitJsonObject told = null;
            if (state != null && state.TryGetValue("chrome", out var c)) told = c as KitJsonObject;
            var scheme = told != null && told.TryGetValue("scheme", out var s) ? s as string : null;
            bool dark = scheme == "dark" || (scheme != "light" && KitWindow.SystemScheme() == "dark");
            var grey = dark ? GreyDark : GreyLight;
            Color ground = Read(told, "ground") ?? Parse(grey[0]).Value,
                panel = Read(told, "chrome") ?? Read(told, "ground") ?? Parse(grey[1]).Value,
                ink = Read(told, "text") ?? Parse(grey[2]).Value;
            // the mixes measure up to the sets of looks.json: the third ink about a quarter of the way to the panel,
            // the rule about four fifths; the hover and the type on ink as look.js makes them
            return new Palette
            {
                Dark = dark, Panel = panel, Ink = ink, Ink3 = Mix(ink, panel, 0.28), Rule = Mix(ink, panel, 0.8),
                InkHover = Mix(ink, ground, 0.16), OnInk = dark ? ground : Color.White,
            };
        }

        static Color? Read(KitJsonObject o, string key) => o != null && o.TryGetValue(key, out var v) ? Parse(v as string) : null;

        static Color? Parse(string hex)
        {
            if (hex == null || hex.Length != 7 || hex[0] != '#') return null;
            if (!int.TryParse(hex.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return null;
            return Color.FromArgb(rgb >> 16 & 0xFF, rgb >> 8 & 0xFF, rgb & 0xFF);
        }

        static Color Mix(Color a, Color b, double t) =>
            Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    // The window's own pieces drawn the way the page draws its own (DESIGN.md): the look's panel and ink, small radii,
    // the body face, and buttons as the page's buttons are (a solid ink one for the action, a line one for cancelling).
    // The notification area's menu and the window's few questions use them, instead of Windows's grey ones.
    static class Look
    {
        // A length of the page (96-dpi units) in pixels at a scale.
        public static int Px(double dip, int dpi) => (int)Math.Round(dip * dpi / 96.0);

        static bool HasCjk(string text)
        {
            foreach (var c in text ?? "") if (c >= 0x2e80 && c <= 0xffef) return true;
            return false;
        }

        // The page's body face: Segoe UI for Latin text, Microsoft YaHei UI where there is Chinese; sized in pixels as
        // the page's are.
        public static Font Body(string text, double px, int dpi, bool strong = false)
        {
            var cjk = HasCjk(text);
            var family = cjk ? "Microsoft YaHei UI" : strong ? "Segoe UI Semibold" : "Segoe UI";
            var style = strong && cjk ? FontStyle.Bold : FontStyle.Regular;
            return new Font(family, (float)(px * dpi / 96.0), style, GraphicsUnit.Pixel);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        // Windows 11 rounds the window's corners, with its own smoothing and shadow, and draws its edge in the rule's
        // colour (the page's panels: a 1 px rule, rounded). True when it does; before Windows 11 the corners stay square
        // and Frame() draws the edge.
        public static bool Round(IntPtr hwnd, Color edge)
        {
            int round = 2;  // DWMWCP_ROUND
            try
            {
                if (DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int)) != 0) return false;
                int colour = ColorTranslator.ToWin32(edge);
                DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref colour, sizeof(int));
                return true;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException) { return false; }
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

        // The scale of the screen a window is on, asked of Windows as the kernel does: on the kernel's window a form's
        // DeviceDpi was seen at 100% on a 175% screen, and the exit question came out a third of its size.
        public static int DpiOf(Form window) => window.IsHandleCreated ? (int)GetDpiForWindow(window.Handle) : DpiAtCursor();

        // The scale of the screen under the pointer (where a menu or a question from the notification area appears).
        public static int DpiAtCursor()
        {
            try
            {
                if (GetDpiForMonitor(MonitorFromPoint(Cursor.Position, 2 /* nearest */), 0, out var x, out _) == 0) return (int)x;
            }
            catch { /* before Windows 8.1 */ }
            return 96;
        }

        // The edge where Windows does not draw one: a 1 px rule.
        public static void Frame(Graphics g, Size size, int dpi, Color rule)
        {
            int w = Math.Max(1, Px(1, dpi));
            using (var b = new SolidBrush(rule))
            {
                g.FillRectangle(b, 0, 0, size.Width, w);
                g.FillRectangle(b, 0, size.Height - w, size.Width, w);
                g.FillRectangle(b, 0, 0, w, size.Height);
                g.FillRectangle(b, size.Width - w, 0, w, size.Height);
            }
        }

        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Fill(Graphics g, Color colour, RectangleF r, float radius)
        {
            using (var path = Rounded(r, radius))
            using (var b = new SolidBrush(colour)) g.FillPath(b, path);
        }

        // A line of a given width inside the rectangle, its corners rounded.
        public static void Line(Graphics g, Color colour, RectangleF r, float radius, float width)
        {
            var inner = RectangleF.Inflate(r, -width / 2, -width / 2);
            using (var path = Rounded(inner, Math.Max(0, radius - width / 2)))
            using (var p = new Pen(colour, width)) g.DrawPath(p, path);
        }

        // The window's edge drawn into a picture of it, for checking the look without the app running: the corners
        // Windows 11 rounds, cut, and the rule along the edge.
        public static Bitmap Edged(Bitmap content, int dpi, Color rule)
        {
            var bmp = new Bitmap(content.Width, content.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float radius = Px(8, dpi);
                using (var path = Rounded(new RectangleF(0, 0, content.Width, content.Height), radius))
                using (var brush = new TextureBrush(content)) g.FillPath(brush, path);
                Line(g, rule, new RectangleF(0, 0, content.Width, content.Height), radius, 1);
            }
            return bmp;
        }
    }

    // The notification area's menu: a panel of the look in use, its lines 36 high, the line under the pointer (or chosen
    // with the arrow keys) inked as the page's line buttons are under the pointer. It closes when anything else is
    // clicked, and on Esc.
    sealed class DepotMenu : Form
    {
        readonly string[] labels;
        readonly Action[] actions;
        readonly int dpi;
        readonly Palette look;
        readonly Rectangle[] rows;
        int lit = -1;
        bool rounded;

        public DepotMenu(string[] labels, Action[] actions, int dpi, Palette look)
        {
            this.labels = labels;
            this.actions = actions;
            this.dpi = dpi;
            this.look = look;
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            BackColor = look.Panel;
            DoubleBuffered = true;
            int pad = Px(5), line = Px(36), width = Px(200), gap = Px(9);
            rows = new Rectangle[labels.Length];
            int y = pad;
            for (int i = 0; i < labels.Length; i++)
            {
                using (var f = Look.Body(labels[i], 13.5, dpi)) width = Math.Max(width, TextRenderer.MeasureText(labels[i], f).Width + 2 * Px(16) + 2 * pad);
                if (i > 0) y += gap;        // the rule between lines
                rows[i] = new Rectangle(pad, y, 0, line);
                y += line;
            }
            for (int i = 0; i < rows.Length; i++) rows[i].Width = width - 2 * pad;
            ClientSize = new Size(width, y + pad);
        }

        int Px(double dip) => Look.Px(dip, dpi);

        // Opened at the pointer, kept within the screen (above and to the left of it when the taskbar is below).
        public void Open()
        {
            var at = Cursor.Position;
            var area = Screen.FromPoint(at).WorkingArea;
            int x = Math.Min(at.X, area.Right - Width), y = at.Y - Height;
            if (y < area.Top) y = Math.Min(at.Y, area.Bottom - Height);
            Location = new Point(Math.Max(area.Left, x), y);
            Show();
            Activate();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            rounded = Look.Round(Handle, look.Rule);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < rows.Length; i++)
            {
                if (i > 0)
                {
                    int y = rows[i].Top - Px(9) / 2 - 1, inset = Px(12);
                    using (var b = new SolidBrush(look.Rule)) g.FillRectangle(b, inset, y, Width - 2 * inset, Math.Max(1, Px(1)));
                }
                if (i == lit) Look.Fill(g, look.Ink, rows[i], Px(5));
                var text = new Rectangle(rows[i].X + Px(16), rows[i].Y, rows[i].Width - Px(32), rows[i].Height);
                using (var f = Look.Body(labels[i], 13.5, dpi))
                    TextRenderer.DrawText(g, labels[i], f, text, i == lit ? look.OnInk : look.Ink,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
            if (!rounded) Look.Frame(g, ClientSize, dpi, look.Rule);
        }

        int RowAt(Point p)
        {
            for (int i = 0; i < rows.Length; i++) if (rows[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int now = RowAt(e.Location);
            if (now != lit) { lit = now; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = RowAt(e.Location);
            if (i >= 0) Run(i);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
            {
                int step = e.KeyCode == Keys.Down ? 1 : -1;
                lit = lit < 0 ? (step > 0 ? 0 : rows.Length - 1) : (lit + step + rows.Length) % rows.Length;
                Invalidate();
            }
            else if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) && lit >= 0) Run(lit);
        }

        void Run(int i)
        {
            var action = actions[i];
            Close();
            BeginInvokeLater(action);
        }

        // after the menu has gone, so that a question it opens is not closed with it
        static void BeginInvokeLater(Action action)
        {
            var t = new Timer { Interval = 1 };
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); action(); };
            t.Start();
        }

        // For checking the look without the app running: the menu with its edge as Windows 11 draws it.
        public static Bitmap Picture(string[] labels, int dpi, int litRow, Palette look)
        {
            using (var m = new DepotMenu(labels, new Action[labels.Length], dpi, look) { lit = litRow, rounded = true })
            using (var bmp = new Bitmap(m.Width, m.Height))
            {
                m.DrawToBitmap(bmp, new Rectangle(Point.Empty, m.Size));
                return Look.Edged(bmp, dpi, look.Rule);
            }
        }
    }

    // A question or a notice in the page's confirmation style (the delete dialog): a title, a sentence or two, and the
    // buttons at the bottom right; Esc cancels, Enter takes the button in focus (Cancel first, so that a stray key does
    // nothing irreversible).
    sealed class DepotDialog : Form
    {
        readonly string title, body;
        readonly string[] labels;           // the buttons, left to right; the last one is the action
        readonly int dpi;
        readonly Palette look;
        Rectangle[] buttons = new Rectangle[0];
        int focus, hover = -1;
        bool rounded, showFocus;
        Rectangle titleBox, bodyBox;
        Point dragFrom;

        DepotDialog(string title, string body, string[] labels, int dpi, Palette look)
        {
            this.title = title;
            this.body = body;
            this.labels = labels;
            this.dpi = dpi;
            this.look = look;
            focus = labels.Length > 1 ? 0 : labels.Length - 1;
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            KeyPreview = true;
            BackColor = look.Panel;
            Text = title;
            DoubleBuffered = true;
            Lay();
        }

        int Px(double dip) => Look.Px(dip, dpi);

        // The page's measures: 22 / 24 / 20 around, the title 19 px, the text 13.5 px, 18 above the buttons, buttons 48
        // high with 16 at either side of their words, 10 between them.
        void Lay()
        {
            int width = Px(440), inner = width - 2 * Px(24);
            var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            int y = Px(22);
            using (var f = Look.Body(title, 19, dpi, true))
            {
                var s = TextRenderer.MeasureText(title, f, new Size(inner, int.MaxValue), flags);
                titleBox = new Rectangle(Px(24), y, inner, s.Height);
                y += s.Height;
            }
            if (!string.IsNullOrEmpty(body))
            {
                y += Px(10);
                using (var f = Look.Body(body, 13.5, dpi))
                {
                    var s = TextRenderer.MeasureText(body, f, new Size(inner, int.MaxValue), flags);
                    bodyBox = new Rectangle(Px(24), y, inner, s.Height);
                    y += s.Height;
                }
            }
            y += Px(18);
            int height = Px(48), right = width - Px(24);
            buttons = new Rectangle[labels.Length];
            for (int i = labels.Length - 1; i >= 0; i--)
            {
                using (var f = Look.Body(labels[i], 14, dpi, true))
                {
                    int w = Math.Max(Px(96), TextRenderer.MeasureText(labels[i], f).Width + 2 * Px(16));
                    buttons[i] = new Rectangle(right - w, y, w, height);
                    right -= w + Px(10);
                }
            }
            ClientSize = new Size(width, y + height + Px(20));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            rounded = Look.Round(Handle, look.Rule);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            using (var f = Look.Body(title, 19, dpi, true)) TextRenderer.DrawText(g, title, f, titleBox, look.Ink, flags);
            if (!string.IsNullOrEmpty(body))
                using (var f = Look.Body(body, 13.5, dpi)) TextRenderer.DrawText(g, body, f, bodyBox, look.Ink3, flags);
            for (int i = 0; i < buttons.Length; i++) PaintButton(g, i);
            if (!rounded) Look.Frame(g, ClientSize, dpi, look.Rule);
        }

        // The page's .btn: 8 px corners; the action solid ink, the other a 1.5 px rule line, inked under the pointer.
        void PaintButton(Graphics g, int i)
        {
            RectangleF r = buttons[i];
            bool action = i == buttons.Length - 1, over = i == hover;
            float radius = Px(8), line = Math.Max(1f, (float)(1.5 * dpi / 96.0));
            if (action) Look.Fill(g, over ? look.InkHover : look.Ink, r, radius);
            else if (over) Look.Fill(g, look.Ink, r, radius);
            else Look.Line(g, look.Rule, r, radius, line);
            using (var f = Look.Body(labels[i], 14, dpi, true))
                TextRenderer.DrawText(g, labels[i], f, buttons[i], action || over ? look.OnInk : look.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            if (i == focus && (ContainsFocus || showFocus))
            {
                // the page's :focus-visible: a 2 px ink ring, 2 px out
                float ring = Math.Max(1f, Px(2)), gap = Px(2);
                Look.Line(g, look.Ink, RectangleF.Inflate(r, gap + ring, gap + ring), radius + gap + ring, ring);
            }
        }

        int ButtonAt(Point p)
        {
            for (int i = 0; i < buttons.Length; i++) if (buttons[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (e.Button == MouseButtons.Left && ButtonAt(dragFrom) < 0)
            {
                Location = new Point(Location.X + e.X - dragFrom.X, Location.Y + e.Y - dragFrom.Y);     // moved by any empty part
                return;
            }
            int now = ButtonAt(e.Location);
            if (now != hover) { hover = now; Cursor = now >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover >= 0) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            dragFrom = e.Location;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = ButtonAt(e.Location);
            if (e.Button == MouseButtons.Left && i >= 0 && i == ButtonAt(dragFrom)) Choose(i);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) Choose(focus);
            else if (e.KeyCode == Keys.Tab || e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                int step = e.KeyCode == Keys.Left || (e.KeyCode == Keys.Tab && e.Shift) ? -1 : 1;
                focus = (focus + step + buttons.Length) % buttons.Length;
                Invalidate();
            }
        }

        protected override bool IsInputKey(Keys key) => (key & Keys.KeyCode) == Keys.Tab || base.IsInputKey(key);

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); Invalidate(); }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Invalidate(); }

        void Choose(int i)
        {
            DialogResult = i == buttons.Length - 1 ? DialogResult.OK : DialogResult.Cancel;
            Close();
        }

        // Centred on the window when it is in view, else on the screen under the pointer; in front of everything,
        // as it may be asked from the notification area while the window is hidden.
        static DialogResult Show(Form owner, string title, string body, string[] labels, Palette look)
        {
            bool shown = owner != null && owner.Visible && owner.WindowState != FormWindowState.Minimized;
            int dpi = shown ? Look.DpiOf(owner) : Look.DpiAtCursor();
            using (var d = new DepotDialog(title, body, labels, dpi, look))
            {
                var area = shown ? owner.Bounds : Screen.FromPoint(Cursor.Position).WorkingArea;
                d.Location = new Point(area.Left + (area.Width - d.Width) / 2, area.Top + (area.Height - d.Height) / 2);
                d.TopMost = !shown;
                return shown ? d.ShowDialog(owner) : d.ShowDialog();
            }
        }

        public static bool Ask(Form owner, string title, string body, string action, string cancel, Palette look) =>
            Show(owner, title, body, new[] { cancel, action }, look) == DialogResult.OK;

        public static void Tell(Form owner, string title, string body, string ok, Palette look) => Show(owner, title, body, new[] { ok }, look);

        // For checking the look without the app running: the dialog drawn into a picture at a scale, with its edge as
        // Windows 11 draws it and the focus on its first button as it opens.
        public static Bitmap Picture(string title, string body, string action, string cancel, int dpi, Palette look, int hoverButton = -1)
        {
            using (var d = new DepotDialog(title, body, cancel == null ? new[] { action } : new[] { cancel, action }, dpi, look)
                { hover = hoverButton, rounded = true, showFocus = true })
            using (var bmp = new Bitmap(d.Width, d.Height))
            {
                d.DrawToBitmap(bmp, new Rectangle(Point.Empty, d.Size));
                return Look.Edged(bmp, dpi, look.Rule);
            }
        }
    }
}
