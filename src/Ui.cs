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

namespace Neon75ExtremeAutoProfile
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

        public static Color ProfileColor(int p)
        {
            switch (p)
            {
                case 0: return Color.FromArgb(46, 107, 230);
                case 1: return Color.FromArgb(26, 158, 86);
                case 2: return Color.FromArgb(214, 122, 0);
                case 3: return Color.FromArgb(122, 77, 232);
                default: return TextSub;
            }
        }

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
            GraphicsPath p = new GraphicsPath();
            if (radius <= 0 || r.Width < 4 || r.Height < 4)
            {
                p.AddRectangle(r);
                return p;
            }
            int d = radius * 2;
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

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || Menu == null) return;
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
                using (SolidBrush b = new SolidBrush(_hover ? Theme.Hover : Theme.Card)) g.FillPath(b, p);
                using (Pen pen = new Pen(Theme.Border)) g.DrawPath(pen, p);
            }
            int caretW = UiScale.S(22);
            Rectangle tr = new Rectangle(UiScale.S(10), 0, Math.Max(10, Width - caretW - UiScale.S(10)), Height);
            TextRenderer.DrawText(g, ValueText, Font, tr, Theme.Text,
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
            using (SolidBrush b = new SolidBrush(Theme.TextSub)) g.FillPolygon(b, pts);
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

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(Theme.Card)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(Theme.Border))
                e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.TextSub;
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
