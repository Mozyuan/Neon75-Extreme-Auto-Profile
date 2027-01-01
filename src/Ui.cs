using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Neon75ExtremeTool
{    // ============================ 界面外观 ============================
    internal static class Theme
    {
        public static Color Bg = Color.FromArgb(246, 247, 250);
        public static Color Card = Color.White;
        public static Color Border = Color.FromArgb(229, 230, 235);
        public static Color Hover = Color.FromArgb(242, 243, 245);
        public static Color Text = Color.FromArgb(31, 35, 41);
        public static Color TextSub = Color.FromArgb(100, 106, 115);
        public static Color Accent = Color.FromArgb(46, 107, 230);
        public static Color AccentHover = Color.FromArgb(64, 124, 240);
        public static Color AccentDark = Color.FromArgb(35, 88, 200);
        public static Color Success = Color.FromArgb(26, 158, 86);
        public static Color Danger = Color.FromArgb(201, 51, 33);
        public static Color DangerSoft = Color.FromArgb(255, 241, 240);

        // 侧灯颜色是用户自己定的：浅色直接拿去当文字会糊在白底上，
        // 所以把三个通道等比压暗到亮度够看，色相和彩度都不变
        public static Color ReadableOn(Color c)
        {
            double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            if (lum <= 100) return c;
            double k = 100.0 / lum;
            return Color.FromArgb((int)Math.Round(c.R * k), (int)Math.Round(c.G * k), (int)Math.Round(c.B * k));
        }
    }

    // 高分屏：按 DPI 比例缩放所有坐标（WinForms 自己不会缩）
    internal static class UiScale
    {
        public static float F = 1f;

        public static int S(int v)
        {
            return (int)Math.Round(v * F);
        }

        public static void Apply(Control root)
        {
            if (F <= 1.001f) return;
            root.SuspendLayout();
            ScaleChildren(root);
            root.ResumeLayout();
        }

        private static void ScaleChildren(Control parent)
        {
            for (int i = 0; i < parent.Controls.Count; i++)
            {
                Control c = parent.Controls[i];
                c.Location = new Point(S(c.Location.X), S(c.Location.Y));
                if (c is ToggleSwitch) continue;    // 开关自己按 DPI 算尺寸，再乘一次就重了
                if (c.Dock == DockStyle.None)
                {
                    c.Size = new Size(S(c.Width), S(c.Height));
                }
                else if (c.Dock == DockStyle.Top || c.Dock == DockStyle.Bottom)
                {
                    // 靠边停靠的控件在停靠方向上仍有显式高度，必须一起放大
                    c.Height = S(c.Height);
                }
                else if (c.Dock == DockStyle.Left || c.Dock == DockStyle.Right)
                {
                    c.Width = S(c.Width);
                }
                if (c.Dock != DockStyle.Fill && c.MinimumSize != Size.Empty)
                    c.MinimumSize = new Size(S(c.MinimumSize.Width), S(c.MinimumSize.Height));
                if (c.Padding != Padding.Empty)
                    c.Padding = new Padding(S(c.Padding.Left), S(c.Padding.Top), S(c.Padding.Right), S(c.Padding.Bottom));
                ScaleChildren(c);
            }
        }
    }

    internal static class Draw
    {
        public static GraphicsPath Round(Rectangle r, int radius)
        {
            return Round(new RectangleF(r.X, r.Y, r.Width, r.Height), radius);
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            if (radius <= 0 || r.Width < 4 || r.Height < 4)
            {
                p.AddRectangle(r);
                return p;
            }
            float d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // 扁平开关：左边一句话，右边一个胶囊轨道 + 圆滑块。点整块都能切。
    // 尺寸自己按 DPI 算（不交给 UiScale 缩放），位置仍由 UiScale 缩放。
    internal sealed class ToggleSwitch : Control
    {
        public event EventHandler CheckedChanged;

        // 开状态的粉直接取应用图标里的主粉（#F38FAF），跟托盘/窗口图标是同一个色
        public Color OnColor = Color.FromArgb(243, 143, 175);
        public Color OnColorHover = Color.FromArgb(252, 166, 193);
        public Color OnColorDown = Color.FromArgb(224, 116, 152);

        private bool _checked;
        private bool _hover, _down;
        private float _pos;                 // 0=关 1=开；切换时在两者之间缓动
        private System.Windows.Forms.Timer _anim;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Theme.Card;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                Animate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        // 初始化用：不触发事件、不做动画，直接把滑块放到终点
        public void SetCheckedSilently(bool v)
        {
            _checked = v;
            _pos = v ? 1f : 0f;
            Invalidate();
        }

        // 右端要多留出来：轨道贴着 ClientRectangle 右边界画时，最后 1px 的抗锯齿会被裁掉
        public void Fit()
        {
            int tw = TextRenderer.MeasureText(Text == null ? "" : Text, Font).Width;
            Size = new Size(tw + UiScale.S(12) + UiScale.S(46), UiScale.S(26));
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Fit();
            Invalidate();
        }

        private void Animate()
        {
            if (_anim == null)
            {
                _anim = new System.Windows.Forms.Timer();
                _anim.Interval = 16;
                _anim.Tick += delegate
                {
                    float target = _checked ? 1f : 0f;
                    float d = target - _pos;
                    if (Math.Abs(d) < 0.03f) { _pos = target; _anim.Stop(); }
                    else _pos += d * 0.42f;     // 指数逼近，约 100ms 到位
                    Invalidate();
                };
            }
            if (!_anim.Enabled) _anim.Start();
        }

        protected override void OnMouseEnter(EventArgs e) { if (Enabled) { _hover = true; Invalidate(); } base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (Enabled && e.Button == MouseButtons.Left) { _down = true; Invalidate(); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool flip = Enabled && _down && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
            _down = false;
            if (flip) Checked = !Checked;
            Invalidate();
            base.OnMouseUp(e);
        }

        private static Color Mix(Color a, Color b, float t)
        {
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            return Color.FromArgb(
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);

            int trackW = UiScale.S(38), trackH = UiScale.S(22);
            int trackX = Width - UiScale.S(4) - trackW;
            int trackY = (Height - trackH) / 2;

            Rectangle tr = new Rectangle(0, 0, Math.Max(10, trackX - UiScale.S(12)), Height);
            TextRenderer.DrawText(g, Text, Font, tr, Enabled ? Theme.Text : Color.FromArgb(158, 162, 170),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            Color off = (!Enabled || _hover) ? Color.FromArgb(203, 206, 214) : Color.FromArgb(215, 218, 225);
            Color on = !Enabled ? Color.FromArgb(208, 211, 218)
                : (_down ? OnColorDown : (_hover ? OnColorHover : OnColor));
            using (GraphicsPath p = Draw.Round(new Rectangle(trackX, trackY, trackW, trackH), trackH / 2))
            using (SolidBrush b = new SolidBrush(Mix(off, on, _pos)))
                g.FillPath(b, p);

            int pad = UiScale.S(2);
            int knob = trackH - pad * 2;
            int span = trackW - knob - pad * 2;
            int kx = trackX + pad + (int)Math.Round(span * _pos);
            int ky = trackY + pad;
            using (SolidBrush sh = new SolidBrush(Color.FromArgb(_pos > 0.5f ? 34 : 26, 20, 22, 30)))
                g.FillEllipse(sh, kx, ky + UiScale.S(1), knob, knob);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.FillEllipse(b, kx, ky, knob, knob);
        }
    }

    // 扁平圆角按钮，三种样式：主按钮 / 普通 / 危险
    internal sealed class FlatButton : Button
    {
        public bool Primary;
        public bool DangerStyle;

        public FlatButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Font = new Font("Microsoft YaHei UI", 9f);
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
            TabStop = false;
        }

        private bool _hover;
        private bool _down;

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);

            Color back, fore, border;
            if (Primary)
            {
                back = _down ? Theme.AccentDark : (_hover ? Theme.AccentHover : Theme.Accent);
                fore = Color.White;
                border = back;
            }
            else if (DangerStyle)
            {
                back = _down ? Theme.DangerSoft : (_hover ? Theme.DangerSoft : Theme.Card);
                fore = Theme.Danger;
                border = Color.FromArgb(238, 206, 201);
            }
            else
            {
                back = _down ? Theme.Border : (_hover ? Theme.Hover : Theme.Card);
                fore = Theme.Text;
                border = Theme.Border;
            }

            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            int rad = Math.Max(3, Height / 6);
            using (GraphicsPath p = Draw.Round(r, rad))
            {
                using (SolidBrush b = new SolidBrush(back)) g.FillPath(b, p);
                using (Pen pen = new Pen(border)) g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, Text, Font, r, fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // 下拉选择框（替代系统 ComboBox，样式可控）
    internal sealed class ChoiceBox : Control
    {
        public string ValueText = "";
        public ContextMenuStrip Menu;

        public ChoiceBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Theme.Card;
        }

        private bool _hover;

        protected override void OnMouseEnter(EventArgs e) { if (Enabled) { _hover = true; Invalidate(); } base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!Enabled || e.Button != MouseButtons.Left || Menu == null) return;
            Menu.Show(this, new Point(0, Height + 2));
        }

        public void SetValue(string text)
        {
            ValueText = text ?? "";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Draw.Round(r, 5))
            {
                using (SolidBrush b = new SolidBrush((_hover && Enabled) ? Theme.Hover : Theme.Card)) g.FillPath(b, p);
                using (Pen pen = new Pen(Enabled ? Theme.Border : Color.FromArgb(232, 234, 240))) g.DrawPath(pen, p);
            }
            int caretW = UiScale.S(22);
            Rectangle tr = new Rectangle(UiScale.S(10), 0, Math.Max(10, Width - caretW - UiScale.S(10)), Height);
            TextRenderer.DrawText(g, ValueText, Font, tr, Enabled ? Theme.Text : Color.FromArgb(158, 162, 170),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            // 右侧倒三角
            int cw = UiScale.S(8);
            int cx = Width - caretW / 2 - UiScale.S(6);
            int cy = Height / 2 - UiScale.S(1);
            Point[] pts = new Point[]
            {
                new Point(cx - cw / 2, cy - cw / 4),
                new Point(cx + cw / 2, cy - cw / 4),
                new Point(cx, cy + cw / 3)
            };
            using (SolidBrush b = new SolidBrush(Enabled ? Theme.TextSub : Color.FromArgb(198, 201, 208))) g.FillPolygon(b, pts);
        }
    }

    // 菜单配色：白底、灰边、悬停浅灰、勾选蓝色，去掉系统渐变
    internal sealed class MenuColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected { get { return Theme.Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.Hover; } }
        public override Color MenuItemPressedGradientBegin { get { return Theme.Hover; } }
        public override Color MenuItemPressedGradientEnd { get { return Theme.Hover; } }
        public override Color MenuBorder { get { return Theme.Border; } }
        public override Color MenuItemBorder { get { return Theme.Hover; } }
        public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
        public override Color SeparatorDark { get { return Theme.Border; } }
        public override Color SeparatorLight { get { return Theme.Card; } }
        public override Color CheckBackground { get { return Theme.Card; } }
        public override Color CheckSelectedBackground { get { return Theme.Card; } }
        public override Color CheckPressedBackground { get { return Theme.Card; } }
    }

    internal sealed class MenuTheme : ToolStripProfessionalRenderer
    {
        public MenuTheme() : base(new MenuColors()) { RoundedEdges = false; }

        // 底色铺满整个窗口，圆角交给 DWM 去裁：
        // 自己用 Region 切出来的圆角是锯齿边，而且贴着边的描边会被切掉一截。
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(MenuSkin.Card))
                e.Graphics.FillRectangle(b, new Rectangle(0, 0, e.ToolStrip.Width, e.ToolStrip.Height));
        }

        // 边框不用自己画：DWM 给圆角窗口自带一条 1-2px 的灰边（实测 #979797 左右），
        // 再叠一层浅色只会把它冲淡，反而更糊。
        // 但实机上看不到这条边：Win11 给 popup 加了圆角却没画边框，菜单就成了一张没轮廓的
        // 浅灰块。所以这里补一条线，线要压在 0.5px 处 —— 画在整数 0 上会被窗口边界裁掉一半，
        // 看着仍然像没有边。半径跟着 DWM 圆角走，四角仍由 DWM 裁。
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            ToolStrip ts = e.ToolStrip;
            if (ts == null || ts.Width < 6 || ts.Height < 6) return;

            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(0.5f, 0.5f, ts.Width - 1f, ts.Height - 1f);
            using (GraphicsPath p = Draw.Round(r, MenuSkin.RadiusPx() - 0.5f))
            using (Pen pen = new Pen(Color.FromArgb(214, 216, 222), 1f))
                g.DrawPath(pen, p);
            g.SmoothingMode = old;
        }

        // 悬停也走圆角，左右留一点缝，才像浮在卡片上的高亮条
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            ToolStripItem it = e.Item;
            if (it == null || !it.Selected || !it.Enabled) return;
            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // 菜单项的实际宽度可能比下拉窗口还宽（AutoSize 后没重算），高亮要按窗口宽度截一下
            int ix = UiScale.S(4), iy = UiScale.S(2);
            int iw = Math.Min(it.Width, e.ToolStrip.ClientSize.Width) - ix * 2;
            Rectangle r = new Rectangle(ix, iy,
                Math.Max(2, iw), Math.Max(2, it.Height - iy * 2));
            using (GraphicsPath p = Draw.Round(r, UiScale.S(5)))
            using (SolidBrush b = new SolidBrush(MenuSkin.Hover))
                g.FillPath(b, p);
            g.SmoothingMode = old;
        }

        // 分隔线两头缩进，别顶着圆角
        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(MenuSkin.Line))
                g.DrawLine(p, UiScale.S(10), y, e.Item.Width - UiScale.S(10), y);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = (e.Item != null && e.Item.Enabled) ? Theme.TextSub : Theme.Border;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.TextSub;
            // ToolStripItem 的文字是贴着行顶画的：实测把 Padding 的上下值怎么改，墨迹都固定离行顶 5px。
            // 于是文字看着偏上、悬停高亮和分隔线看着偏下。这里把文字矩形撑成整行并强制垂直居中。
            if (e.Item != null && e.TextRectangle.Height > 0 && e.TextRectangle.Height < e.Item.Height)
            {
                e.TextRectangle = new Rectangle(e.TextRectangle.X, 0, e.TextRectangle.Width, e.Item.Height);
                e.TextFormat = e.TextFormat | TextFormatFlags.VerticalCenter;
            }
            base.OnRenderItemText(e);
        }

        // 勾用矢量画：字体里的 ✓ 在小图标框里会偏下、下半截被裁掉（看着像埋进行里），
        // 改成按“整行高度”定位、按墨迹居中的折线，任何行高/DPI 都不会被切。
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            if (e == null || e.Item == null || e.Graphics == null) return;
            Rectangle ib = e.Item.Bounds;
            Rectangle r = e.ImageRectangle;
            if (ib.Height < 6) return;

            float s = Math.Min(ib.Height - UiScale.S(10), r.Width);
            if (s < 10f) s = Math.Min(ib.Height - UiScale.S(6), Math.Max(r.Width, 12));
            if (s < 6f) s = 6f;

            float cx = r.Left + r.Width / 2f;
            float cy = ib.Top + ib.Height / 2f;   // 行中线；上下 Padding 对称，所以这就是视觉中心
            float x = cx - s / 2f;
            float y = cy - s / 2f;

            PointF[] pts = new PointF[]
            {
                new PointF(x + s * 0.04f, y + s * 0.53f),
                new PointF(x + s * 0.35f, y + s * 0.86f),
                new PointF(x + s * 0.97f, y + s * 0.15f)
            };

            SmoothingMode old = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(Theme.Accent, Math.Max(1.6f, s * 0.15f)))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                e.Graphics.DrawLines(p, pts);
            }
            e.Graphics.SmoothingMode = old;
        }
    }

    // 菜单外皮：圆角淡灰卡片 + 统一字号间距。
    // 窗口本身是矩形的，圆角靠 Region 裁出来；裁的半径和画的一致，不然边会露方角。
    internal static class MenuSkin
    {
        // 不用纯白：Win11 的菜单是带一点灰的，纯白浮在浅色背景上塑料感很重
        public static Color Card = Color.FromArgb(249, 249, 251);
        public static Color Hover = Color.FromArgb(232, 233, 238);
        public static Color Line = Color.FromArgb(223, 224, 229);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;

        // Win11 的 DWM 能给弹出窗口加抗锯齿圆角和柔和阴影，比自己裁 Region 干净得多。
        // 返回 false 就退回 Region 硬裁（Win10 上没有这个属性）。
        public static bool DwmRound(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                if (Environment.OSVersion.Version.Build < 22000) return false;
                int pref = DWMWCP_ROUND;
                return DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) == 0;
            }
            catch { return false; }
        }

        public static int RadiusPx()
        {
            // 跟着 DWM 的圆角走：100% 下 7px，150% 下约 10px
            return Math.Max(4, UiScale.S(7));
        }

        public static void Apply(ContextMenuStrip m)
        {
            if (m == null) return;
            m.Renderer = new MenuTheme();
            m.Font = new Font("Microsoft YaHei UI", 9f);
            m.BackColor = Card;
            m.ShowImageMargin = false;
            m.ShowCheckMargin = false;
            m.DropShadowEnabled = true;
            // 圆角占掉四个角，上下留白必须比它宽，否则第一项顶在弧线上
            m.Padding = new Padding(UiScale.S(8), UiScale.S(12), UiScale.S(8), UiScale.S(10));
            m.HandleCreated += delegate
            {
                if (!DwmRound(m.Handle))
                {
                    // 老系统兜底：没有 DWM 圆角就自己裁
                    m.SizeChanged += delegate { ClipRound(m); };
                    ClipRound(m);
                }
            };
            m.Opening += delegate { SpaceSeparators(m.Items); };
        }

        // 分隔线默认瘦成一条、紧贴上下两项，看着像被挤在中间。给上下各撑开一段
        public static void SpaceSeparators(ToolStripItemCollection items)
        {
            if (items == null || items.Count == 0) return;
            for (int i = 0; i < items.Count; i++)
            {
                ToolStripItem it = items[i];
                ToolStripSeparator sep = it as ToolStripSeparator;
                if (sep != null) sep.Margin = new Padding(0, UiScale.S(4), 0, UiScale.S(4));

                ToolStripMenuItem mi = it as ToolStripMenuItem;
                if (mi != null && mi.DropDownItems.Count > 0) SpaceSeparators(mi.DropDownItems);
            }

            // ToolStripDropDownMenu 在弹出时会把外层 Padding 改写成 Top=2/Bottom=2（实测：
            // 设 12 进去、生效的是 2），所以上下留白设多少都不算数，只能靠首尾项的 Margin 撑。
            ToolStripItem first = items[0];
            ToolStripItem last = items[items.Count - 1];
            first.Margin = new Padding(first.Margin.Left, UiScale.S(8), first.Margin.Right, first.Margin.Bottom);
            last.Margin = new Padding(last.Margin.Left, last.Margin.Top, last.Margin.Right, UiScale.S(8));
        }

        public static void ClipRound(ToolStripDropDown m)
        {
            if (m == null) return;
            int w = m.Width, h = m.Height;
            if (w < 12 || h < 12) return;
            Region old = m.Region;
            using (GraphicsPath p = Draw.Round(new Rectangle(0, 0, w, h), RadiusPx()))
                m.Region = new Region(p);
            if (old != null) old.Dispose();
        }

        // 二级菜单是独立的 ToolStripDropDownMenu，外皮要单独套
        public static void ApplyDropDown(ToolStripMenuItem owner)
        {
            if (owner == null) return;
            ToolStripDropDownMenu dd = owner.DropDown as ToolStripDropDownMenu;
            if (dd == null) return;
            dd.ShowImageMargin = false;
            dd.ShowCheckMargin = false;
            dd.Font = owner.Font;
            dd.Renderer = new MenuTheme();
            dd.BackColor = Card;
            dd.DropShadowEnabled = true;
            dd.Padding = new Padding(UiScale.S(8), UiScale.S(12), UiScale.S(8), UiScale.S(10));
            dd.HandleCreated += delegate
            {
                if (!DwmRound(dd.Handle))
                {
                    dd.SizeChanged += delegate { ClipRound(dd); };
                    ClipRound(dd);
                }
            };
            dd.Opening += delegate { SpaceSeparators(dd.Items); };
        }
    }

    // 顶栏状态条：一个小圆点 + 一行文字，圆点绿=正常、红=告警
    internal sealed class HeadBar : Panel
    {
        private string _text = "";
        private bool _ok = true;

        public HeadBar()
        {
            DoubleBuffered = true;
            Dock = DockStyle.Top;
            BackColor = Theme.Card;
            Font = new Font("Microsoft YaHei UI", 9f);
            Padding = new Padding(16, 0, 16, 0);
        }

        public void SetStatus(string text, bool ok)
        {
            text = text ?? "";
            if (_text == text && _ok == ok) return;
            _text = text;
            _ok = ok;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(Theme.Card)) g.FillRectangle(b, ClientRectangle);

            int d = UiScale.S(9);
            int cy = Height / 2;
            int x = Padding.Left;
            Color dot = _ok ? Theme.Success : Theme.Danger;
            using (SolidBrush b = new SolidBrush(dot))
                g.FillEllipse(b, x, cy - d / 2, d, d);

            Rectangle tr = new Rectangle(x + d + UiScale.S(9), 0,
                Math.Max(10, Width - Padding.Left - Padding.Right - d - UiScale.S(9)), Height);
            TextRenderer.DrawText(g, _text, Font, tr, _ok ? Theme.Text : Theme.Danger,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.PathEllipsis);

            using (Pen p = new Pen(Theme.Border))
                g.DrawLine(p, 0, Height - 1, Width, Height - 1);
        }
    }

    // 顶栏状态：text 是显示文案，ok=false 用红字
    internal sealed class LinkStatus
    {
        public string Text;
        public bool Ok;
    }

}

