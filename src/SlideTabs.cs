// 顶部选项条 + 会滑动的页面宿主。
//
// 这两个控件是一对：点上面的选项时，选项条里的白色滑块横移、下面的页面整体平移，
// 两个动作同时发生、同样的时长和缓动，看起来像在翻一张左右并排的纸。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Neon75ExtremeTool
{
    // ============================ 分段选择器 ============================
    // 一条浅灰底槽，里面一个白色胶囊滑块停在当前项下面。
    // 两处都用它：窗口顶部切页的选项条、音乐页里的主灯亮度档（0~4）。
    // 不用系统 TabControl：它的凸起页签跟这套自绘控件不是一种语言。
    internal sealed class Segmented : Control
    {
        private string[] _items = new string[0];
        private Rectangle[] _cells = new Rectangle[0];
        private int _sel = 0;
        private int _hover = -1;
        private float _pos = 0f;            // 滑块位置，以“第几项”为单位，切换时缓动
        private long _t0;                   // 缓动起点（毫秒）
        private float _from = 0f;           // 缓动起点位置
        private System.Windows.Forms.Timer _anim;
        private static readonly Stopwatch Watch = Stopwatch.StartNew();

        private const int ANIM_MS = 200;

        public event EventHandler SelectionChanged;

        public Segmented()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Theme.Bg;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        public string[] Items
        {
            get { return _items; }
            set
            {
                _items = (value == null) ? new string[0] : value;
                if (_sel >= _items.Length) _sel = _items.Length - 1;
                if (_sel < 0) _sel = 0;
                _pos = _sel;
                Relayout();
                Invalidate();
            }
        }

        public int SelectedIndex
        {
            get { return _sel; }
            set { Select(value, true); }
        }

        // animate = false 用于初始化，省掉一次没必要的滑动
        public void Select(int index, bool animate)
        {
            if (_items.Length == 0) return;
            if (index < 0) index = 0;
            if (index >= _items.Length) index = _items.Length - 1;
            bool changed = (index != _sel);
            _sel = index;

            if (!animate) { StopAnim(); _pos = index; }
            else if (Math.Abs(_pos - index) > 0.001f)
            {
                _from = _pos;
                _t0 = Watch.ElapsedMilliseconds;
                StartAnim();
            }

            Invalidate();
            if (changed && SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
        }

        private int SlotH() { return UiScale.S(30); }

        private int CellW(string s)
        {
            int tw = TextRenderer.MeasureText(s == null ? "" : s, Font).Width;
            return tw + UiScale.S(28);
        }

        private int TotalW()
        {
            int w = 0;
            for (int i = 0; i < _cells.Length; i++) w += _cells[i].Width;
            return w;
        }

        private void Relayout()
        {
            int h = SlotH();
            int y = (Height - h) / 2;
            Rectangle[] arr = new Rectangle[_items.Length];
            int x = 0;
            for (int i = 0; i < _items.Length; i++)
            {
                int w = CellW(_items[i]);
                arr[i] = new Rectangle(x, y, w, h);
                x += w;
            }
            _cells = arr;
            Size = new Size(Math.Max(1, TotalW()), UiScale.S(46));
        }

        private void StartAnim()
        {
            if (_anim == null)
            {
                _anim = new System.Windows.Forms.Timer();
                _anim.Interval = 16;
                _anim.Tick += delegate
                {
                    float t = (float)(Watch.ElapsedMilliseconds - _t0) / ANIM_MS;
                    if (t >= 1f || t < 0f)
                    {
                        _pos = _sel;
                        _anim.Stop();
                    }
                    else
                    {
                        float p = 1f - (float)Math.Pow(1f - t, 3);   // ease-out cubic
                        _pos = _from + (_sel - _from) * p;
                    }
                    Invalidate();
                };
            }
            if (!_anim.Enabled) _anim.Start();
        }

        private void StopAnim()
        {
            if (_anim != null) _anim.Stop();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Relayout();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = Enabled ? HitTest(e.X, e.Y) : -1;
            if (hit != _hover) { _hover = hit; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != -1) { _hover = -1; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            int hit = HitTest(e.X, e.Y);
            if (hit >= 0) Select(hit, true);
        }

        private int HitTest(int x, int y)
        {
            for (int i = 0; i < _cells.Length; i++)
                if (_cells[i].Contains(x, y)) return i;
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            if (_cells.Length == 0) return;

            int h = _cells[0].Height;
            Rectangle slot = new Rectangle(0, _cells[0].Top, TotalW(), h);
            using (GraphicsPath p = Draw.Round(slot, h / 2))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(234, 236, 241)))
                g.FillPath(b, p);

            // 滑块：按 _pos 在相邻两个格子的位置和宽度之间插值，切换时宽度也跟着变
            int i0 = (int)Math.Floor(_pos);
            if (i0 < 0) i0 = 0;
            if (i0 > _cells.Length - 1) i0 = _cells.Length - 1;
            int i1 = Math.Min(_cells.Length - 1, i0 + 1);
            float f = _pos - i0;
            if (f < 0f) f = 0f;
            if (f > 1f) f = 1f;

            float lx = _cells[i0].Left + (_cells[i1].Left - _cells[i0].Left) * f;
            float lw = _cells[i0].Width + (_cells[i1].Width - _cells[i0].Width) * f;
            int inset = UiScale.S(2);
            RectangleF kr = new RectangleF(lx + inset, _cells[0].Top + inset, lw - inset * 2, h - inset * 2);
            using (GraphicsPath p = Draw.Round(kr, (h - inset * 2) / 2f))
            {
                using (SolidBrush b = new SolidBrush(Color.White)) g.FillPath(b, p);
                using (Pen pen = new Pen(Color.FromArgb(222, 225, 232))) g.DrawPath(pen, p);
            }

            // 文字
            for (int i = 0; i < _cells.Length; i++)
            {
                bool on = (i == _sel);
                Color c = !Enabled ? Color.FromArgb(176, 180, 188)
                    : (on ? Theme.Text : (_hover == i ? Theme.Text : Theme.TextSub));
                TextRenderer.DrawText(g, _items[i], Font, _cells[i], c,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _anim != null)
            {
                try { _anim.Stop(); _anim.Dispose(); } catch { }
                _anim = null;
            }
            base.Dispose(disposing);
        }
    }

    // ============================ 滑动页面宿主 ============================
    // 所有页面等宽、首尾排成一条横向长条，切换时整条唯一平移。
    // 好处是两页同时存在：来回切不重建控件，正在编辑的输入、表格选中行都不会丢。
    internal sealed class SlideHost : Panel
    {
        private readonly List<Control> _pages = new List<Control>();
        private int _current = 0;
        private int _target = 0;            // 动画要停到的页
        private int _moving = -1;           // 正在滑的那一页（-1 表示没有）
        private int _offset = 0;            // 正在滑的那一页当前的 X
        private int _from = 0;
        private int _to = 0;
        private long _t0;
        private System.Windows.Forms.Timer _clock;
        private bool _animating;
        private int _frames;
        private long _frameSum;
        private long _lastTick;
        private long _lastSeen;
        private long _maxGap;
        private long _maxLayoutMs;
        private int _gc0;
        private double _acc;
        private const int MAX_STEP_MS = 50;   // 单帧时间上限，见 AnimTick 里的说明
        private static readonly Stopwatch Watch = Stopwatch.StartNew();

        // 自测用：动画结束时报一次实际帧数，看滑动到底跑在多少 fps 上
        internal static Action<string> Trace;
        // 自测用：推进时间但不移动任何控件，用来判断空档是不是我们自己画出来的
        internal static bool NoMove;

        // 330ms 走一屏。原来 220ms 等于每秒 5800px，60Hz 屏幕上每显示一帧要跨近 100px，
        // 人眼看到的就是一条拖影——不是渲染残留，是速度本身太快、采样太跳。
        // 放慢到 330ms 后每帧跨约 65px，再配 ease-in-out 让起步也慢，观感才清楚。
        private const int ANIM_MS = 400;

        public SlideHost()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            // 宿主默认就该填满中间那块区域。不设的话它是普通 Panel 的 300x150，
            // 会盖在顶栏上、把两页都挤进一个角落——这个默认值必须写在类里，不能指望调用方记得。
            Dock = DockStyle.Fill;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // 宿主绘制时跳过被子页盖住的区域。
                // 不加的话每帧都要把自己整个客户区（含页下面那块）刷一遍背景，
                // 和页自己的绘制抢同一片像素，这也是“同一帧里新旧画面混在一起”的来源之一。
                cp.Style |= 0x02000000;   // WS_CLIPCHILDREN
                return cp;
            }
        }

        public int CurrentIndex { get { return _current; } }
        public int PageCount { get { return _pages.Count; } }

        public void AddPage(Control page)
        {
            if (page == null) return;
            page.Dock = DockStyle.None;
            // 页本身也开双缓冲。页里全是自绘控件，不平滑的话整页平移时
            // 背景和控件会分两次刷上去，看起来像“抖”而不是“滑”。
            try
            {
                typeof(Panel).GetProperty("DoubleBuffered",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    .SetValue(page, true, null);
            }
            catch { }
            page.Parent = this;
            // Z 序：后加的页压在前一页上面。叠放式转场要靠这个，
            // 否则新页滑进来会被前一页挡住。
            try { page.BringToFront(); } catch { }
            _pages.Add(page);
            DoLayout();
        }

        // 转场形态：true = 两页并排整条平移（两页一起走）；false = 叠放（只动轻的那页，表格页不动）
        internal static bool WholeStrip = true;

        public void GoTo(int index, bool animate)
        {
            if (_pages.Count == 0) return;
            if (index < 0) index = 0;
            if (index >= _pages.Count) index = _pages.Count - 1;

            int w = ClientSize.Width;
            if (w <= 0) { _current = index; return; }

            int target = -index * w;
            // 判“已经在目标位置”要看实际位置，不能看 index == _current：
            // 动画中途 _current 还停在上一页，按它判断会把中点当成终点，直接跳过去。
            if (!animate || _offset == target)
            {
                StopAnim();
                _current = index;
                _moving = -1;
                _offset = WholeStrip ? target : 0;
                DoLayout();
                return;
            }

            _target = index;
            // 已经在往同一个目标走了，就别重置：否则连点同一个页，
            // 每点一下都把 400ms 重新计时一遍，看起来像动画被“按住重播”。
            if (_animating && _to == target) return;
            _t0 = Watch.ElapsedMilliseconds;
            if (WholeStrip)
            {
                // 从画面的实际位置接上。中途再点等于“改道”，不是“回到起点重播”。
                _moving = -1;
                _from = _offset;
                _to = target;
            }
            else if (index > _current)
            {
                // 往后翻：新页在上层，从右侧滑进来盖住当前页
                _moving = index;
                _from = w;
                _to = 0;
            }
            else
            {
                // 往回翻：当前页在上层，向右滑出去，露出下面的目标页
                _moving = _current;
                _from = 0;
                _to = w;
            }
            _offset = _from;
            DoLayout();
            StartAnim();
        }

        // 驱动用固定节拍定时器，不用 Application.Idle。
        // 实测（这台机器、这个窗口，完全不动控件只推进时间）：Idle 平均 180ms 才触发一次，
        // 空档 300~420ms，5 帧就跑不动——因为 Idle 要求消息队列真空，
        // 而进程里 .NET 的 SystemEvents 隐藏窗口、系统广播、输入事件都会让队列非空。
        // 定时器是确定性的：每 15ms 必定来一次，不受队列忙闲影响。
        private void StartAnim()
        {
            _animating = true;
            _frames = 0;
            _frameSum = 0;
            _maxGap = 0;
            _maxLayoutMs = 0;
            _gc0 = GC.CollectionCount(0);
            _acc = 0;
            _lastTick = _t0;
            _lastSeen = _t0;
            if (_clock == null)
            {
                _clock = new System.Windows.Forms.Timer();
                _clock.Interval = 15;
                _clock.Tick += AnimTick;
            }
            _clock.Start();
        }

        private void AnimTick(object sender, EventArgs e)
        {
            if (!_animating) return;
            long now = Watch.ElapsedMilliseconds;
            // 记最长空档：卡顿真正发生在“两帧之间没人来”，光看帧数看不出来
            long gap = now - _lastSeen;
            _lastSeen = now;
            if (gap > _maxGap) _maxGap = gap;

            // 进度按累加帧时间走，且单帧最多算 MAX_STEP_MS。
            // 这一条是给卡顿兜底：如果中间冻结了 300ms，按真实时间算曲线会直接跳到终点，
            // 观感就是“卡住然后瞬移”。截断之后同样的卡顿只会让整段变慢一点，
            // 位置不会跳，眼睛看到的是连续的。
            long dt = gap;
            if (dt > MAX_STEP_MS) dt = MAX_STEP_MS;
            _acc += dt;
            double t = _acc / ANIM_MS;
            if (t >= 1.0)
            {
                _current = _target;
                _moving = -1;
                _offset = WholeStrip ? -_current * ClientSize.Width : 0;
                StopAnim();
                DoLayout();
                Invalidate();
                return;
            }
            // ease-in-out cubic：起步和落点都慢，中段快。
            // 原来用 ease-out 是起步最快，正好把速度峰值压在开头，拖影最重的位置就在第一眼看到的地方。
            float p = t < 0.5
                ? (float)(4.0 * t * t * t)
                : 1f - (float)(Math.Pow(-2.0 * t + 2.0, 3) / 2.0);
            int want = _from + (int)Math.Round((_to - _from) * p);
            if (want == _offset) return;   // 位置没动就别白刷一遍
            _frames++;
            _frameSum += now - _lastTick;
            _lastTick = now;
            _offset = want;
            if (NoMove) return;
            long lt = Watch.ElapsedMilliseconds;
            DoLayout();
            long layoutMs = Watch.ElapsedMilliseconds - lt;
            if (layoutMs > _maxLayoutMs) _maxLayoutMs = layoutMs;
        }

        private void StopAnim()
        {
            if (!_animating) return;
            _animating = false;
            if (_clock != null) _clock.Stop();
            if (Trace != null)
            {
                long total = Watch.ElapsedMilliseconds - _t0;
                double avg = _frames > 0 ? (double)_frameSum / _frames : 0;
                double fps = total > 0 ? _frames * 1000.0 / total : 0;
                Trace(string.Format("滑动 {0}ms：{1} 帧，平均 {2:0.0}ms，最长空档 {3}ms，单次布局最长 {4}ms，GC {5} 次，起点 {6} 终点 {7}（约 {8:0} fps）",
                    total, _frames, avg, _maxGap, _maxLayoutMs,
                    GC.CollectionCount(0) - _gc0, _from, _to, fps));
            }
        }

        private void DoLayout()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            for (int i = 0; i < _pages.Count; i++)
            {
                int x;
                if (WholeStrip)
                {
                    x = i * w + _offset;              // 首尾排成一条，整条平移
                }
                else if (i == _moving) x = _offset;   // 叠放：正在滑的那一页用动画偏移
                else if (i <= _current) x = 0;         // 当前页和更靠前的页都在原位，叠着
                else x = w;                             // 更靠后的页停在外侧等着进来
                _pages[i].SetBounds(x, 0, w, h);
            }
        }

        // 必须裁掉露在宿主外面的部分。但不设 Region：给窗口设了 Region 就退出 DWM 的合成路径，
        // 每次绘制都要按形状做区域运算，整窗动一下就慢一截。子窗口本来就会被父客户区裁，
        // 绘制时再加一道 Graphics.SetClip 就够了。
        private void ClipToBounds()
        {
            if (Region != null)
            {
                Region old = Region;
                Region = null;
                try { old.Dispose(); } catch { }
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ClipToBounds();
            // 改尺寸时直接停在目标页上，别把动画半截留在中间
            if (_animating)
            {
                StopAnim();
                _current = _target;
            }
            _moving = -1;
            _offset = WholeStrip ? -_current * ClientSize.Width : 0;
            DoLayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopAnim();
                if (_clock != null)
                {
                    try { _clock.Dispose(); } catch { }
                    _clock = null;
                }
            }
            base.Dispose(disposing);
        }
    }

    // ============================ 大标签 ============================
    // 和 Segmented 的区别：不是挤在左边的一条小胶囊，而是把整条顶栏等分成几块，
    // 每块就是一个大按钮。选中块用白底 + 底部主色线，和下面白色的内容区连成一片；
    // 未选中块留灰底，所以「当前在哪一页」不用找，扫一眼整条就知道。
    internal sealed class BigTabs : Control
    {
        private string[] _items = new string[0];
        private int _sel = 0;
        private int _hover = -1;
        private Font _bold;

        public event EventHandler SelectionChanged;

        public BigTabs()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Font = new Font("Microsoft YaHei UI", 10f);
            Cursor = Cursors.Hand;
        }

        public string[] Items
        {
            get { return _items; }
            set
            {
                _items = value ?? new string[0];
                if (_sel > _items.Length - 1) _sel = Math.Max(0, _items.Length - 1);
                Invalidate();
            }
        }

        public int SelectedIndex { get { return _sel; } }

        // animate 参数只为和 Segmented 的调用方式对齐：这里切换是瞬时的，
        // 平滑感由下面的 SlideHost 负责，标签自己再动一次反而抢戏。
        public void Select(int index, bool animate)
        {
            if (_items.Length == 0) return;
            if (index < 0) index = 0;
            if (index > _items.Length - 1) index = _items.Length - 1;
            if (index == _sel) return;
            _sel = index;
            Invalidate();
            if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
        }

        private int HitTest(int x)
        {
            if (_items.Length == 0 || Width <= 0) return -1;
            int i = (int)Math.Floor((double)x * _items.Length / Width);
            if (i < 0 || i > _items.Length - 1) return -1;
            return i;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = Enabled ? HitTest(e.X) : -1;
            if (hit != _hover) { _hover = hit; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != -1) { _hover = -1; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            int hit = HitTest(e.X);
            if (hit >= 0) Select(hit, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Bg);
            if (_items.Length == 0 || Width < 20) return;

            if (_bold == null) _bold = new Font(Font, FontStyle.Bold);

            int h = Height;
            int n = _items.Length;
            float cw = (float)Width / n;

            for (int i = 0; i < n; i++)
            {
                int x0 = (int)Math.Round(cw * i);
                int x1 = (int)Math.Round(cw * (i + 1));
                Rectangle r = new Rectangle(x0, 0, Math.Max(1, x1 - x0), h);
                bool on = i == _sel;

                if (on)
                {
                    using (SolidBrush b = new SolidBrush(Theme.Card)) g.FillRectangle(b, r);
                    using (SolidBrush b = new SolidBrush(Theme.Accent))
                        g.FillRectangle(b, new Rectangle(r.X, h - UiScale.S(3), r.Width, UiScale.S(3)));
                }
                else
                {
                    if (_hover == i)
                        using (SolidBrush b = new SolidBrush(Theme.Hover)) g.FillRectangle(b, r);
                    // 未选中块的下沿和顶栏齐平，整条看起来是一条完整的边
                    using (Pen p = new Pen(Theme.Border))
                        g.DrawLine(p, r.X, h - 1, r.Right - 1, h - 1);
                    // 和左边那块之间立一条竖线（右边那块是白底时，这条线就是分界）
                    if (i > 0)
                        using (Pen p = new Pen(Theme.Border)) g.DrawLine(p, r.X, 0, r.X, h - 1);
                }

                Color c = !Enabled ? Color.FromArgb(176, 180, 188)
                    : (on ? Theme.Text : (_hover == i ? Theme.Text : Theme.TextSub));
                TextRenderer.DrawText(g, _items[i], on ? _bold : Font, r, c,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _bold != null)
            {
                try { _bold.Dispose(); } catch { }
                _bold = null;
            }
            base.Dispose(disposing);
        }
    }
}
