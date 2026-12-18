using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace HotUploadPreview
{
    /// <summary>导航栏图标类型（全部用几何线条自绘，不依赖图片资源）。</summary>
    enum NavIcon { Avatar, World, Folder, Queue, Download, User, Lock }

    static class Theme
    {
        // 明亮粉紫：底图之上铺白色柔光玻璃，文字用深梅色，保证任何底图上都清晰。
        public static readonly Color Back = Color.FromArgb(12, 8, 16);
        public static readonly Color Side = Color.FromArgb(18, 13, 24);
        public static readonly Color Surface = Color.FromArgb(34, 26, 46);
        public static readonly Color Input = Color.FromArgb(28, 21, 38);
        public static readonly Color Line = Color.FromArgb(74, 58, 92);
        public static readonly Color Ink = Color.FromArgb(243, 238, 250);
        public static readonly Color Muted = Color.FromArgb(170, 155, 188);
        public static readonly Color Mint = Color.FromArgb(255, 96, 166);   // 主色：樱桃粉
        public static readonly Color Cyan = Color.FromArgb(178, 142, 255);   // 次色：薰衣草紫
        public static readonly Color Amber = Color.FromArgb(255, 200, 140);
        public static readonly Color Red = Color.FromArgb(255, 118, 140);

        // 玻璃层参数
        public static readonly Color PanelTint = Color.FromArgb(150, 14, 9, 18);
        public static readonly Color CardTint = Color.FromArgb(222, 30, 22, 42);
        public static readonly int CardAlpha = 232;
        public static readonly Color Glow = Color.FromArgb(255, 140, 200);

        public static float Scale = 1;
        public static int S(float x) { return (int)Math.Round(x * Scale); }
        public static Font Font(float size, bool bold = false, bool latin = false)
        {
            return new Font(latin ? "Bahnschrift" : "Microsoft YaHei UI", size * Scale,
                bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }
        public static GraphicsPath Round(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
        public static void Bounds(Control c, int x, int y, int w, int h)
        {
            c.SetBounds(S(x), S(y), S(w), S(h));
        }
        public static Color Blend(Color a, Color b, int alpha)
        {
            int t = Math.Max(0, Math.Min(255, alpha));
            return Color.FromArgb(255,
                (a.R * (255 - t) + b.R * t) / 255,
                (a.G * (255 - t) + b.G * t) / 255,
                (a.B * (255 - t) + b.B * t) / 255);
        }

        /// <summary>在指定方框里画一个 24 单位网格的线性图标。</summary>
        public static void DrawIcon(Graphics g, NavIcon kind, Rectangle box, Color color)
        {
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float k = Math.Min(box.Width, box.Height) / 24f;
            g.TranslateTransform(box.X + (box.Width - 24 * k) / 2f, box.Y + (box.Height - 24 * k) / 2f);
            g.ScaleTransform(k, k);
            using (var pen = new Pen(color, 1.9f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                switch (kind)
                {
                    case NavIcon.World:
                        g.DrawEllipse(pen, 3.5f, 3.5f, 17f, 17f);
                        g.DrawLine(pen, 3.5f, 12f, 20.5f, 12f);
                        g.DrawEllipse(pen, 8.5f, 3.6f, 7f, 16.8f);
                        break;
                    case NavIcon.Folder:
                        using (var path = Round(new Rectangle(3, 6, 18, 13), 4)) g.DrawPath(pen, path);
                        using (var tab = Round(new Rectangle(3, 3, 9, 7), 2)) g.DrawPath(pen, tab);
                        break;
                    case NavIcon.Queue:
                        g.DrawRectangle(pen, 3.5f, 4f, 5f, 5f);
                        g.DrawRectangle(pen, 3.5f, 14.5f, 5f, 5f);
                        g.DrawLine(pen, 11.5f, 6.5f, 20.5f, 6.5f);
                        g.DrawLine(pen, 11.5f, 17f, 20.5f, 17f);
                        break;
                    case NavIcon.Download:
                        g.DrawLine(pen, 12f, 3.5f, 12f, 14.5f);
                        g.DrawLine(pen, 6.8f, 9.4f, 12f, 15f);
                        g.DrawLine(pen, 17.2f, 9.4f, 12f, 15f);
                        g.DrawLine(pen, 4f, 19.6f, 20f, 19.6f);
                        break;
                    case NavIcon.Lock:
                        using (var body = Round(new Rectangle(4, 10, 16, 11), 3)) g.DrawPath(pen, body);
                        g.DrawArc(pen, 7.5f, 3.2f, 9f, 11f, 180f, 180f);
                        g.DrawLine(pen, 12f, 14.4f, 12f, 16.8f);
                        break;
                    default: // Avatar / User
                        g.DrawEllipse(pen, 8.4f, 3.4f, 7.2f, 7.2f);
                        g.DrawArc(pen, 4f, 12.6f, 16f, 14f, 202f, 136f);
                        break;
                }
            }
            g.Restore(state);
        }
    }

    /// <summary>
    /// 窗口底图：把 assets/ui-background.jpg 以「铺满裁切」方式画到整窗，再压一层白色柔光。
    /// 每个控件各自画自己那一块（按屏幕坐标裁片），因此不需要 WinForms 的透明背景，
    /// 不会有闪烁，也不会因为嵌套而错位。
    /// </summary>
    static class Backdrop
    {
        static Image source;
        static Bitmap canvas;
        static int canvasW, canvasH;
        static readonly object sync = new object();

        public static Image Source
        {
            get { EnsureSource(); return source; }
        }

        static IEnumerable<string> Candidates()
        {
            string env = Environment.GetEnvironmentVariable("HOTUPLOAD_BACKGROUND");
            if (!string.IsNullOrEmpty(env)) { yield return env; }
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] dirs = new string[]
            {
                Path.Combine(baseDir, "_runtime", "assets"),
                Path.Combine(baseDir, "assets"),
                AppDomain.CurrentDomain.BaseDirectory,
                Directory.GetCurrentDirectory(),
            };
            foreach (string dir in dirs)
            {
                if (string.IsNullOrEmpty(dir)) continue;
                foreach (string name in new string[] { "ui-background.jpg", "ui-background.png", "mianchuan-background.jpg", "mianchuan-background.png" })
                {
                    yield return Path.Combine(dir, name);
                }
            }
        }

        static void EnsureSource()
        {
            if (source != null) return;
            lock (sync)
            {
                if (source != null) return;
                foreach (string candidate in Candidates())
                {
                    try
                    {
                        if (!File.Exists(candidate)) continue;
                        using (var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            // 复制一份，避免原文件被占用，也让 Image.FromStream 的延迟解码不依赖流生命周期
                            var ms = new MemoryStream();
                            stream.CopyTo(ms);
                            ms.Position = 0;
                            source = Image.FromStream(ms);
                        }
                        return;
                    }
                    catch { }
                }
                source = Fallback(1920, 1080);
            }
        }

        static Bitmap Fallback(int w, int h)
        {
            var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            using (var brush = new LinearGradientBrush(new Rectangle(0, 0, w, h),
                Color.FromArgb(255, 186, 214), Color.FromArgb(196, 166, 240), 35f))
            {
                g.FillRectangle(brush, 0, 0, w, h);
                using (var glow = new LinearGradientBrush(new Rectangle(0, 0, w, h / 2),
                    Color.FromArgb(190, 255, 246, 251), Color.FromArgb(0, 255, 246, 251), 90f))
                    g.FillRectangle(glow, 0, 0, w, h / 2);
            }
            return bmp;
        }

        static void EnsureCanvas(int width, int height)
        {
            if (canvas != null && canvasW == width && canvasH == height) return;
            if (width <= 0 || height <= 0) return;
            Image src = Source;
            var bmp = new Bitmap(width, height);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                // 铺满裁切
                float scale = Math.Max((float)width / src.Width, (float)height / src.Height);
                int dw = (int)Math.Ceiling(src.Width * scale), dh = (int)Math.Ceiling(src.Height * scale);
                int dx = (width - dw) / 2, dy = (height - dh) / 2;
                g.DrawImage(src, new Rectangle(dx, dy, dw, dh));
                // 深色压暗：保留人物的粉色轮廓，把整体压成夜里的壁纸
                using (var flat = new SolidBrush(Color.FromArgb(168, 8, 5, 12)))
                    g.FillRectangle(flat, 0, 0, width, height);
                using (var wash = new LinearGradientBrush(new Rectangle(0, 0, width, height),
                    Color.FromArgb(58, 24, 10, 36), Color.FromArgb(96, 8, 5, 16), 90f))
                    g.FillRectangle(wash, 0, 0, width, height);
                // 右上角一点粉光，呼应人物发色
                using (var glow = new GraphicsPath())
                {
                    glow.AddEllipse(width - width / 2, -height / 3, width / 2, height * 2 / 3);
                    using (var brush = new PathGradientBrush(glow))
                    {
                        brush.CenterColor = Color.FromArgb(92, 255, 110, 180);
                        brush.SurroundColors = new Color[] { Color.FromArgb(0, 255, 150, 200) };
                        g.FillPath(brush, glow);
                    }
                }
                // 左侧再压暗一档，让图标轨道和正文拉开层次
                using (var side = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, width / 2), height),
                    Color.FromArgb(126, 8, 5, 14), Color.FromArgb(0, 8, 5, 14), 0f))
                    g.FillRectangle(side, 0, 0, width / 2, height);
                using (var top = new LinearGradientBrush(new Rectangle(0, 0, width, Math.Max(1, height / 5)),
                    Color.FromArgb(96, 6, 4, 10), Color.FromArgb(0, 6, 4, 10), 90f))
                    g.FillRectangle(top, 0, 0, width, height / 5);
                using (var bottom = new LinearGradientBrush(new Rectangle(0, height - height / 5, width, Math.Max(1, height / 5)),
                    Color.FromArgb(0, 6, 4, 10), Color.FromArgb(150, 6, 4, 10), 90f))
                    g.FillRectangle(bottom, 0, height - height / 5, width, height / 5);
            }
            canvas = bmp;
            canvasW = width;
            canvasH = height;
        }

        /// <summary>给次级窗口挂底图（不铺满子控件，只在留白处露出）。</summary>
        public static void Attach(Form form)
        {
            if (form == null) return;
            form.Paint += delegate(object s, PaintEventArgs e) { Paint(e.Graphics, form); };
            form.Resize += delegate { form.Invalidate(); };
        }

        /// <summary>把底图上对应控件位置的切片画出来。</summary>
        public static void Paint(Graphics g, Control control)
        {
            if (control == null || g == null) return;
            Form form = control.FindForm();
            if (form == null) return;
            Size size = form.ClientSize;
            EnsureCanvas(size.Width, size.Height);
            if (canvas == null) return;
            Point origin = form.PointToScreen(Point.Empty);
            Point me = control.PointToScreen(Point.Empty);
            int x = me.X - origin.X, y = me.Y - origin.Y;
            GraphicsState state = g.Save();
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            try { g.DrawImageUnscaled(canvas, -x, -y); }
            catch { }
            g.Restore(state);
        }

        /// <summary>给需要「完全不透明」的控件用，等于底图上叠满。</summary>
        public static void PaintSolid(Graphics g, Control control, Color color)
        {
            Paint(g, control);
            using (var brush = new SolidBrush(color)) g.FillRectangle(brush, control.ClientRectangle);
        }
    }

    /// <summary>把 Windows 标题栏跟主题对齐（亮色主题用浅色标题栏）。</summary>
    static class WindowChrome
    {
        [DllImport("dwmapi.dll", PreserveSig = true)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public static void ApplyDarkTitleBar(Form form) { Apply(form, 1); }
        public static void ApplyLightTitleBar(Form form) { Apply(form, 0); }

        static void Apply(Form form, int value)
        {
            if (form == null || !form.IsHandleCreated) return;
            try
            {
                int mode = value;
                foreach (int attribute in new int[] { 20, 19 })
                    if (DwmSetWindowAttribute(form.Handle, attribute, ref mode, sizeof(int)) == 0) return;
            }
            catch { }
        }
    }
    /// <summary>玻璃面板：底图 + 半透明填充。替代原来的纯色 Panel。</summary>
    class GlassPanel : Panel
    {
        public Color Tint = Theme.PanelTint;
        public GlassPanel() { DoubleBuffered = true; SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); }
        public GlassPanel(Color tint) : this() { Tint = tint; }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Backdrop.Paint(e.Graphics, this);
            if (Tint.A > 0)
                using (var brush = new SolidBrush(Tint)) e.Graphics.FillRectangle(brush, ClientRectangle);
        }
    }

    class Surface : GlassPanel
    {
        public Color Fill = Theme.Surface;
        public Color Border = Theme.Line;
        public bool Dashed = false;
        /// <summary>true 时按 CardAlpha 半透明填充，让底图透出来。</summary>
        public bool Glassy = true;
        public Surface()
        {
            BackColor = Theme.Back;
            Padding = new Padding(Theme.S(1));
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            Backdrop.Paint(g, this);
            // 卡片主体在背景阶段就画好，透明子控件（SectionTag 等）才能取到正确的卡片色，
            // 而不是露出底图切片。
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width < 2 || r.Height < 2) return;
            int radius = Theme.S(22);
            for (int i = 3; i >= 1; i--)
            {
                using (var shadowPath = Theme.Round(new Rectangle(r.X + 1, r.Y + i + 1, r.Width - 2, r.Height - 2), radius))
                using (var shadow = new SolidBrush(Color.FromArgb(46, 4, 1, 8)))
                    g.FillPath(shadow, shadowPath);
            }
            using (var path = Theme.Round(r, radius))
            using (var b = new SolidBrush(Glassy ? Color.FromArgb(Theme.CardAlpha, Fill) : Fill))
                g.FillPath(b, path);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width < 2 || r.Height < 2) return;
            int radius = Theme.S(22);
            using (var path = Theme.Round(r, radius))
            using (var p = new Pen(Color.FromArgb(Glassy ? 150 : 255, Border)))
            {
                if (Dashed) p.DashPattern = new float[] { 5, 5 };
                g.DrawPath(p, path);
                // 顶部一道白光，模拟玻璃边缘反光
                using (var shine = new LinearGradientBrush(new Rectangle(r.X, r.Y, Math.Max(1, r.Width), Math.Max(1, r.Height / 3)),
                    Color.FromArgb(Glassy ? 40 : 0, Color.White), Color.FromArgb(0, Color.White), 90f))
                using (var inner = Theme.Round(new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, Math.Max(2, Math.Min(r.Height / 3, Theme.S(80)))), radius - 1))
                    g.FillPath(shine, inner);
            }
            base.OnPaint(e);
        }
    }

    class ActionButton : Button
    {
        public bool Primary;
        public bool Selected;
        public bool Quiet;
        public Color? Tint;
        bool hover;
        public ActionButton(string text, bool primary)
        {
            Text = text;
            Primary = primary;
            Font = Theme.Font(15, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Theme.Surface;
            ForeColor = Theme.Ink;
            Cursor = Cursors.Hand;
            AccessibleName = text;
            Quiet = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Backdrop.Paint(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill;
            if (!Enabled) fill = Color.FromArgb(120, 50, 42, 64);
            else if (Tint.HasValue) fill = hover ? Theme.Blend(Tint.Value, Color.White, 26) : Tint.Value;
            else if (Primary) fill = Theme.Mint;
            else if (Selected) fill = Color.FromArgb(56, Theme.Mint);
            else if (hover) fill = Color.FromArgb(255, 52, 40, 68);
            else fill = Color.FromArgb(205, 42, 32, 56);
            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var path = Theme.Round(rect, Theme.S(14)))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(Selected && !Tint.HasValue ? Color.FromArgb(190, Theme.Mint) : Color.FromArgb(Primary || Tint.HasValue ? 0 : 210, Theme.Line)))
            {
                g.FillPath(b, path);
                if (!Quiet || Selected) g.DrawPath(p, path);
            }
            Color ink = Tint.HasValue || Primary ? (Primary && !Tint.HasValue ? Color.White : ForeColor) : Selected ? Theme.Mint : Enabled ? ForeColor : Color.FromArgb(150, Theme.Muted);
            TextRenderer.DrawText(g, Text, Font, rect, ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if (Focused && ShowFocusCues)
            {
                using (var p = new Pen(Color.FromArgb(200, Theme.Mint), 2))
                using (var path = Theme.Round(new Rectangle(4, 4, Width - 9, Height - 9), Theme.S(11))) g.DrawPath(p, path);
            }
        }
    }

    /// <summary>左侧图标轨道按钮：圆角方块 + 几何图标 + 两字说明。</summary>
    class NavIconButton : Control
    {
        public NavIcon Kind;
        public bool Selected;
        string caption;
        bool hover;

        public NavIconButton(NavIcon kind, string caption)
        {
            Kind = kind;
            this.caption = caption ?? "";
            Size = new Size(Theme.S(68), Theme.S(68));
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            AccessibleName = this.caption;
        }

        public string Caption { get { return caption; } set { caption = value; Invalidate(); } }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Backdrop.Paint(g, this);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int block = Theme.S(44);
            var box = new Rectangle((Width - block) / 2, 0, block, block);
            Color fill = Selected ? Theme.Mint
                : hover ? Color.FromArgb(132, 255, 255, 255)
                : Color.FromArgb(72, 255, 255, 255);
            using (var path = Theme.Round(box, Theme.S(15)))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(Selected ? Color.FromArgb(0, Theme.Mint) : Color.FromArgb(120, Theme.Line)))
            {
                g.FillPath(b, path);
                if (!Selected) g.DrawPath(p, path);
            }
            Theme.DrawIcon(g, Kind, new Rectangle(box.X + Theme.S(10), box.Y + Theme.S(10), block - Theme.S(20), block - Theme.S(20)),
                Selected ? Color.White : Theme.Blend(Theme.Muted, Theme.Ink, 120));
            if (!string.IsNullOrEmpty(caption))
            {
                var textRect = new Rectangle(0, box.Bottom + Theme.S(4), Width, Theme.S(16));
                TextRenderer.DrawText(g, caption, Theme.Font(caption.Length > 3 ? 9f : 11f, Selected), textRect,
                    Selected ? Theme.Mint : Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }
    }

    /// <summary>卡片里的分区标题：粉色序号方块 + 标题，替代纯文本的「01 模型文件」。</summary>
    class SectionTag : Control
    {
        public string Index = "01";
        public string Title = "";
        public SectionTag(string index, string title)
        {
            Index = index; Title = title ?? "";
            Height = Theme.S(34);
            Width = Theme.S(280);
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            AccessibleName = index + " " + this.Title;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int box = Theme.S(30);
            var chip = new Rectangle(0, (Height - box) / 2, box, box);
            using (var path = Theme.Round(chip, Theme.S(10)))
            using (var b = new SolidBrush(Color.FromArgb(38, Theme.Mint)))
                g.FillPath(b, path);
            TextRenderer.DrawText(g, Index, Theme.Font(12, true), chip, Theme.Mint,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            var titleRect = new Rectangle(box + Theme.S(11), 0, Math.Max(1, Width - box - Theme.S(11)), Height);
            TextRenderer.DrawText(g, Title, Theme.Font(18, true), titleRect, Theme.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    sealed class ScrollViewport : Panel
    {
        public readonly Control Content;
        readonly HashSet<Control> hooked = new HashSet<Control>();
        int offset, maximum, dragStart, dragOffset;
        bool layingOut, dragging;
        public ScrollViewport(Control content)
        {
            DoubleBuffered = true;
            BackColor = Theme.Back;
            Content = content;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            Controls.Add(content);
            content.SizeChanged += delegate { RefreshViewport(); };
            content.ControlAdded += delegate { RefreshViewport(); };
            content.ControlRemoved += delegate { RefreshViewport(); };
            Resize += delegate { RefreshViewport(); };
            TabStop = true;
            AccessibleName = "可滚动内容区域";
            Hook(content);
        }
        void Hook(Control c)
        {
            if (!hooked.Add(c)) return;
            c.MouseWheel += delegate(object s, MouseEventArgs e) { ScrollBy(-e.Delta * Theme.S(54) / 120); };
            c.ControlAdded += delegate(object s, ControlEventArgs e) { Hook(e.Control); };
            c.Enter += delegate {
                if (layingOut || !c.Visible || c == Content) return;
                var point = PointToClient(c.PointToScreen(Point.Empty));
                if (point.Y < 0) ScrollBy(point.Y - Theme.S(12));
                else if (point.Y + c.Height > Height) ScrollBy(point.Y + c.Height - Height + Theme.S(12));
            };
            foreach (Control child in c.Controls) Hook(child);
        }
        public void RefreshViewport()
        {
            if (layingOut || IsDisposed) return;
            layingOut = true;
            try
            {
                int width = Math.Max(1, ClientSize.Width - Theme.S(14));
                Content.Width = width;
                var list = Content as FlowLayoutPanel;
                if (list != null)
                {
                    int height = 0;
                    foreach (Control row in list.Controls)
                    {
                        row.Width = width;
                        height += row.Height + row.Margin.Top + row.Margin.Bottom;
                        Hook(row);
                    }
                    Content.Height = Math.Max(1, height + Theme.S(2));
                }
                maximum = Math.Max(0, Content.Height - ClientSize.Height);
                offset = Math.Max(0, Math.Min(offset, maximum));
                Content.Location = new Point(0, -offset);
                Invalidate();
            }
            finally { layingOut = false; }
        }
        public void ScrollBy(int pixels)
        {
            offset = Math.Max(0, Math.Min(maximum, offset + pixels));
            Content.Top = -offset; Invalidate();
        }
        public int Offset { get { return offset; } }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Backdrop.Paint(e.Graphics, this);
        }
        protected override void OnMouseWheel(MouseEventArgs e) { ScrollBy(-e.Delta * Theme.S(54) / 120); }
        protected override bool IsInputKey(Keys keyData) { return keyData == Keys.PageDown || keyData == Keys.PageUp || keyData == Keys.Home || keyData == Keys.End || base.IsInputKey(keyData); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.PageDown) ScrollBy(Height - Theme.S(32));
            else if (e.KeyCode == Keys.PageUp) ScrollBy(-Height + Theme.S(32));
            else if (e.KeyCode == Keys.Home) ScrollBy(-maximum);
            else if (e.KeyCode == Keys.End) ScrollBy(maximum);
            base.OnKeyDown(e);
        }
        int ThumbHeight { get { return Math.Max(Theme.S(30), Height * Height / Math.Max(1, Content.Height)); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (maximum > 0 && offset < maximum - Theme.S(2))
            {
                var fadeRect = new Rectangle(0, Height - Theme.S(34), Width, Theme.S(34));
                using (var fade = new System.Drawing.Drawing2D.LinearGradientBrush(fadeRect,
                    Color.FromArgb(0, 12, 8, 16), Color.FromArgb(238, 12, 8, 16), 90f))
                    e.Graphics.FillRectangle(fade, fadeRect);
            }
            if (maximum <= 0) return;
            int h = Math.Min(Height, ThumbHeight), y = maximum == 0 ? 0 : offset * (Height - h) / maximum;
            using (var path = Theme.Round(new Rectangle(Width - Theme.S(7), y + Theme.S(2), Theme.S(4), Math.Max(Theme.S(20), h - Theme.S(4))), Theme.S(2)))
            using (var b = new SolidBrush(Color.FromArgb(64, Theme.Mint)))
                e.Graphics.FillPath(b, path);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.X >= Width - Theme.S(14) && maximum > 0)
            {
                Focus(); dragging = true; Capture = true; dragStart = e.Y; dragOffset = offset;
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) { int target = dragOffset + (e.Y - dragStart) * maximum / Math.Max(1, Height - ThumbHeight); ScrollBy(target - offset); }
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { dragging = false; Capture = false; base.OnMouseUp(e); }
    }
}
