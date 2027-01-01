using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace Neon75ExtremeTool
{
    internal sealed partial class SettingsForm
    {
        // ======================= 音乐播放页 =======================
        // 四个键：cover / coverrhythm / coverlum / coverdevice。
        // 顶上那块是实时预览（左边正在放的封面与曲名，右边按当前灯效画一把键盘），
        // 下面才是设置项。预览只读不写设备：任何取色都在 CoverService 里做完了。
        private void BuildMusicPage(Panel page)
        {
            page.Padding = new Padding(16, 12, 16, 12);

            Panel card = new Panel();
            card.Dock = DockStyle.Fill;
            card.BackColor = Theme.Card;
            card.Padding = new Padding(32, 16, 32, 16);

            // 预览放最上面：它是这一页唯一“看得出效果”的东西
            _shot = new ShotView();
            _shot.Dock = DockStyle.Top;
            _shot.Height = 132;
            card.Controls.Add(_shot);

            _chkCover = new ToggleSwitch();
            _chkCover.Text = "跟随歌曲封面换主灯颜色";
            _chkCover.SetCheckedSilently(_coverEnabled);
            _chkCover.CheckedChanged += delegate { SyncMusicEnabled(); FireLive(true); };
            card.Controls.Add(_chkCover);

            // 两个开关各配一句说明：说明挂在谁身上就只讲谁的事
            coverTip = new Label();
            coverTip.Text = "关闭时，律动使用白光";
            coverTip.AutoSize = true;
            coverTip.ForeColor = Theme.TextSub;
            coverTip.Font = new Font(Font.FontFamily, 8.5f);
            card.Controls.Add(coverTip);

            _chkRhythm = new ToggleSwitch();
            _chkRhythm.Text = "主灯律动（跟着节拍闪）";
            _chkRhythm.SetCheckedSilently(_coverRhythm);
            _chkRhythm.CheckedChanged += delegate { FireLive(true); };
            card.Controls.Add(_chkRhythm);

            rhythmTip = new Label();
            rhythmTip.Text = "关闭时，主灯转为常亮模式";
            rhythmTip.AutoSize = true;
            rhythmTip.ForeColor = Theme.TextSub;
            rhythmTip.Font = new Font(Font.FontFamily, 8.5f);
            card.Controls.Add(rhythmTip);

            lumLabel = new Label();
            lumLabel.Text = "主灯亮度";
            lumLabel.AutoSize = true;
            lumLabel.ForeColor = Theme.Text;
            card.Controls.Add(lumLabel);

            _lumPicker = new Segmented();
            _lumPicker.Items = new string[] { "0", "1", "2", "3", "4" };
            _lumPicker.Select(_coverLum, false);
            _lumPicker.SelectionChanged += delegate { FireLive(true); };
            card.Controls.Add(_lumPicker);

            lumTip = new Label();
            lumTip.Text = "4 最亮，0 等于不点亮主灯。";
            lumTip.AutoSize = true;
            lumTip.ForeColor = Theme.TextSub;
            lumTip.Font = new Font(Font.FontFamily, 8.5f);
            card.Controls.Add(lumTip);

            balLabel = new Label();
            balLabel.Text = "频谱权重";
            balLabel.AutoSize = true;
            balLabel.ForeColor = Theme.Text;
            card.Controls.Add(balLabel);

            _balancePicker = new Segmented();
            _balancePicker.Items = (string[])RhythmEngine.BALANCE_NAMES.Clone();
            _balancePicker.Select(_rhythmBalance, false);
            _balancePicker.SelectionChanged += delegate { FireLive(false); };
            card.Controls.Add(_balancePicker);

            balTip = new Label();
            balTip.Text = BalanceTip(_balancePicker.SelectedIndex);
            balTip.AutoSize = true;
            balTip.ForeColor = Theme.TextSub;
            balTip.Font = new Font(Font.FontFamily, 8.5f);
            card.Controls.Add(balTip);

            // 说明跟着档位走：选哪一档就只说这一档在干什么
            _balancePicker.SelectionChanged += delegate
            {
                balTip.Text = BalanceTip(_balancePicker.SelectedIndex);
            };

            devLabel = new Label();
            devLabel.Text = "采集音频设备";
            devLabel.AutoSize = true;
            devLabel.ForeColor = Theme.Text;
            card.Controls.Add(devLabel);

            _deviceBox = new ChoiceBox();
            _deviceBox.Size = new Size(300, 32);
            _deviceBox.SetValue(DeviceLabel(_coverDevice));
            _deviceBox.Menu = BuildDeviceMenu(_coverDevice);
            card.Controls.Add(_deviceBox);

            devTip = new Label();
            devTip.Text = "律动采集的音频设备，“自动”跟着播放器走。";
            devTip.AutoSize = true;
            devTip.ForeColor = Theme.TextSub;
            devTip.Font = new Font(Font.FontFamily, 8.5f);
            card.Controls.Add(devTip);

            // 角落提示：桌面版官方驱动/升级工具在场时本工具自动让路、暂停灯效；双写键盘有出 bug 的风险。
            // 网页版驱动不调灯效，不挡这一路（实现细节，不写进提示文案）。
            yieldTip = new Label();
            yieldTip.Text = "官方驱动打开时，本工具会自动让路、暂停灯效；请不要同时开着官方驱动使用。";
            yieldTip.AutoSize = true;
            yieldTip.ForeColor = Theme.TextSub;
            yieldTip.Font = new Font(Font.FontFamily, 8.5f);
            card.Controls.Add(yieldTip);

            page.Controls.Add(card);
            _musicCard = card;

            // 预览与设置之间一根细线：上半是“看效果”，下半是“改设置”
            _musicDivider = new Panel();
            _musicDivider.BackColor = Theme.Border;
            card.Controls.Add(_musicDivider);

            card.Resize += delegate { LayoutMusicPage(); };
            LayoutMusicPage();

            SyncMusicEnabled();
            RefreshShot();
        }

        private Panel _musicCard;
        private Label coverTip, rhythmTip, lumLabel, balLabel, lumTip, balTip, devLabel, devTip, yieldTip;
        private Panel _musicDivider;

        // ---- 版面：两列等宽栅格 + 块内三条基线 ----
        // 横向：卡片内宽均分两列（中缝 24），列沿就是唯一的两条左沿 ——
        //   标题、控件、说明一律贴列沿，谁都不单独缩进；分段控件和下拉框都铺满一列，
        //   所以同一行两个控件的左沿、右沿同时对齐，整页读成一张两列的格子。
        // 纵向：每块只有三条基线 —— 标题顶、控件顶、说明顶（控件下沿 3px）。
        //   同一行两个控件高度相同，于是这两条横线是齐的；块与块之间不留死数，
        //   拿卡片剩余高度均分，窗口变高、DPI 变了自动跟着松，永远不会挤出卡片。
        private void LayoutMusicPage()
        {
            Panel card = _musicCard;
            if (card == null) return;

            int innerW = card.ClientSize.Width - card.Padding.Horizontal;
            int innerH = card.ClientSize.Height - card.Padding.Vertical;
            if (innerW < 420 || innerH < 300) return;      // 还没 Dock 好，等下一次 Resize 再来

            int COL1 = card.Padding.Left;
            int gutter = UiScale.S(24);
            int colW = (innerW - gutter) / 2;
            int COL2 = COL1 + colW + gutter;

            int toggleH = UiScale.S(26);
            int segH = UiScale.S(46);
            int boxH = UiScale.S(32);
            int tipH = UiScale.S(19);
            int lh = lumLabel.Height;                       // 标题真高（AutoSize 量出来，别拿常数猜）
            if (lh < UiScale.S(14)) lh = UiScale.S(21);
            int segPad = (segH - UiScale.S(30)) / 2;        // 分段控件框内上方那段透明留白
            int gapLbl = UiScale.S(8);                      // 标题 → 控件（8 的倍数）
            int gapTip = UiScale.S(4);                      // 控件 → 说明（4 的倍数）

            int hA = toggleH + gapTip + tipH;
            int hB = lh + gapLbl - segPad + segH + gapTip + tipH;
            int hC = lh + gapLbl + boxH + gapTip + tipH;

            int dividerY = _shot.Bottom + UiScale.S(8);
            int top = dividerY + UiScale.S(16);
            int limit = card.ClientSize.Height - card.Padding.Bottom;

            // 块间距：剩余高度均分后向下取到 8 的倍数，不出 3/6/21 这种零碎值
            int step = UiScale.S(8);
            int gap = ((limit - top - (hA + hB + hC)) / 2 / step) * step;
            if (gap < step) gap = step;

            _musicDivider.Location = new Point(COL1, dividerY);
            _musicDivider.Size = new Size(innerW, 1);

            // 控件一律左对齐到列沿（COL1 / COL2）；分段控件、下拉框保持各自的原生宽度，
            // 不铺满一列——右沿参差不齐是可以接受的，横向对齐交给列沿这一条线负责。

            // 块一：两个开关（开关自己就带标题，说明压在它下沿）
            int y = top;
            _chkCover.Location = new Point(COL1, y);
            _chkRhythm.Location = new Point(COL2, y);
            coverTip.Location = new Point(COL1, y + toggleH + gapTip);
            rhythmTip.Location = new Point(COL2, y + toggleH + gapTip);

            // 块二：主灯亮度 / 频谱权重
            // 分段控件框比看得见的胶囊高出一圈，定位时把这圈透明留白扣掉，标题才贴得上胶囊
            y += hA + gap;
            int segTop = y + lh + gapLbl - segPad;
            lumLabel.Location = new Point(COL1, y);
            balLabel.Location = new Point(COL2, y);
            _lumPicker.Location = new Point(COL1, segTop);
            _balancePicker.Location = new Point(COL2, segTop);
            lumTip.Location = new Point(COL1, segTop + segH + gapTip);
            balTip.Location = new Point(COL2, segTop + segH + gapTip);

            // 块三：采集音频设备
            y += hB + gap;
            devLabel.Location = new Point(COL1, y);
            _deviceBox.Location = new Point(COL1, y + lh + gapLbl);
            devTip.Location = new Point(COL1, y + lh + gapLbl + boxH + gapTip);

            // 标题压在控件框顶部那段空白上（那圈画的是卡片底色，看不见），
            // 但文字必须压在自己上面，别被控件盖住
            lumLabel.BringToFront();
            balLabel.BringToFront();
            devLabel.BringToFront();

            // 角落提示贴卡片右下：右列底部留白处
            yieldTip.Location = new Point(COL2, limit - tipH);
        }

        // 两个开关不互斥：封面跟色管“颜色从哪来”，律动管“主灯要不要跟着节拍动”。
        // 只开律动时没有封面色，基色用白光——这件事由 CoverService 兜住，
        // 这里不需要把控件置灰（置灰反而让人以为两个必须一起开）。
        private void SyncMusicEnabled()
        {
        }

        // 四档各自的说明：只写当前这一档在做什么（横向怎么补偿 / 竖向跟谁比），
        // 不写"看起来怎样"——那个用户自己看得出来。下标与 RhythmEngine.BALANCE_NAMES 对齐。
        static readonly string[] BAL_TIPS =
        {
            "不做任何补偿，展现真实频谱形状",
            "抵消音乐的自然倾斜，各段在同一水平",
            "按A计权曲线调整，贴近实际人耳听感",
            "每列独立计算基准，突出起伏变化"
        };

        private static string BalanceTip(int idx)
        {
            if (idx < 0 || idx >= BAL_TIPS.Length) return BAL_TIPS[0];
            return BAL_TIPS[idx];
        }

        private static string DeviceLabel(string spec)
        {
            if (string.IsNullOrEmpty(spec) || spec.Equals("auto", StringComparison.OrdinalIgnoreCase))
                return "自动（跟随播放器所在设备）";
            return spec;
        }

        // 设备菜单：自动 + 当前所有活动输出设备。值写设备名（不是 ID），
        // 因为配置里 coverdevice 存的就是“名字里含这个关键词”，跟手改 ini 的语义一致。
        private ContextMenuStrip BuildDeviceMenu(string cur)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Renderer = new MenuTheme();
            m.Font = new Font("Microsoft YaHei UI", 9f);
            m.Padding = new Padding(0, UiScale.S(4), 0, UiScale.S(4));

            List<AudioPick.DeviceRef> devs;
            try { devs = AudioPick.All(); }
            catch { devs = new List<AudioPick.DeviceRef>(); }

            ToolStripMenuItem auto = new ToolStripMenuItem("自动（跟随播放器所在设备）");
            auto.Checked = string.IsNullOrEmpty(cur) || cur.Equals("auto", StringComparison.OrdinalIgnoreCase);
            auto.Padding = new Padding(UiScale.S(4), UiScale.S(3), UiScale.S(18), UiScale.S(3));
            auto.Click += delegate
            {
                _coverDevice = "auto";
                _deviceBox.SetValue(DeviceLabel(_coverDevice));
                FireLive(true);
            };
            m.Items.Add(auto);

            List<string> seen = new List<string>();
            for (int i = 0; i < devs.Count; i++)
            {
                string name = devs[i].Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (seen.Contains(name)) continue;   // 同名设备用一个关键字就能全选中，不重复列
                seen.Add(name);

                string nm = name;
                ToolStripMenuItem it = new ToolStripMenuItem(nm + (devs[i].IsDefault ? "（系统默认）" : ""));
                it.Checked = (cur == nm);
                it.Padding = new Padding(UiScale.S(4), UiScale.S(3), UiScale.S(18), UiScale.S(3));
                it.Click += delegate
                {
                    _coverDevice = nm;
                    _deviceBox.SetValue(nm);
                    FireLive(true);
                };
                m.Items.Add(it);
            }

            // 手改过 ini、写了个当前枚举不到的关键词：也把它列出来，否则用户会以为选择丢了
            if (!string.IsNullOrEmpty(cur) && !cur.Equals("auto", StringComparison.OrdinalIgnoreCase)
                && !seen.Contains(cur))
            {
                ToolStripMenuItem it = new ToolStripMenuItem("（配置里的关键词）" + cur);
                it.Checked = true;
                it.Padding = new Padding(UiScale.S(4), UiScale.S(3), UiScale.S(18), UiScale.S(3));
                m.Items.Add(it);
            }

            m.MinimumSize = new Size(UiScale.S(240), 0);
            return m;
        }

        private void RefreshShot()
        {
            // 页面没停在这一页就别去重画：预览是 60ms 一刷，藏着也刷纯属白烧 CPU
            if (_shot == null || _shot.IsDisposed || !_shot.Visible) return;
            CoverService.CoverShot d = null;
            bool run = false;
            if (_cover != null)
            {
                try { d = _cover.Last; run = _cover.IsRunning; }
                catch { }
            }

            // 柱子的颜色直接看开关：开着跟封面才取快照里的灯色。
            // 原来只在快照为空时才退白光，切开关后快照还是上一首的彩色值，
            // 得等服务重新取一遍色才变——那一段延迟就是"开关切了柱子颜色却慢半拍"。
            bool coverOn = _chkCover != null && _chkCover.Checked;
            int r = 255, g = 255, b = 255;
            if (coverOn && d != null && d.Valid) { r = d.R; g = d.G; b = d.B; }
            int lum = _lumPicker != null ? _lumPicker.SelectedIndex : _coverLum;
            bool rhythm = _chkRhythm != null && _chkRhythm.Checked;
            _shot.SetLamp(r, g, b, lum, rhythm);

            int prof = 0;
            try { if (_currentProfile != null) prof = Math.Max(0, Math.Min(3, _currentProfile())); } catch { }
            bool sideOn = _chkSideLight != null && _chkSideLight.Checked;
            Color side = (_sideColors != null && prof >= 0 && prof < 4) ? _sideColors[prof] : Color.Empty;
            _shot.SetSide(sideOn && side != Color.Empty, side);

            byte[] bars = _barsBuf;
            try { if (_cover != null) _cover.CopyBars(bars); } catch { }
            _shot.SetBars(bars);

            _shot.Update(d, run);
        }
    }

    // ======================= 预览块 =======================
    // 左边封面，右边曲名与状态，下面一行“屏幕色 → 主灯色”。
    // 它只是显示器，不写设备：任何取色都在 CoverService 里做完了。
    internal sealed class ShotView : Control
    {
        private CoverService.CoverShot _data;
        private Image _img;
        private byte[] _thumbRef;
        private bool _running;
        private int _lr, _lg, _lb;       // 主灯当前颜色
        private int _lum = 4;            // 亮度档 0~4
        private bool _rhythm;            // 是否律动
        private byte[] _bars = new byte[15];   // 15 段实时柱值（覆盖整条引用，跨线程读安全）
        private bool _sideOn;            // 侧灯开不开
        private Color _sideColor = Color.Empty;
        private readonly Font _fontTitle;
        private readonly Font _fontBody;
        private readonly Font _fontTag;

        public ShotView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Card;
            _fontTitle = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _fontBody = new Font("Microsoft YaHei UI", 8.5f);
            _fontTag = new Font("Microsoft YaHei UI", 8f);
        }

        public void SetLamp(int r, int g, int b, int lum, bool rhythm)
        {
            if (_lr == r && _lg == g && _lb == b && _lum == lum && _rhythm == rhythm) return;
            _lr = r; _lg = g; _lb = b; _lum = lum; _rhythm = rhythm;
            Invalidate();
        }

        public void SetBars(byte[] b)
        {
            if (b == null) return;
            _bars = b;
            Invalidate();
        }

        public void SetSide(bool on, Color c)
        {
            if (_sideOn == on && _sideColor.ToArgb() == c.ToArgb()) return;
            _sideOn = on; _sideColor = c;
            Invalidate();
        }

        public void Update(CoverService.CoverShot s, bool running)
        {
            _running = running;
            _data = (s != null && s.Valid) ? s : null;

            if (_data == null)
            {
                ReleaseImage();
                _thumbRef = null;
            }
            else if (!ReferenceEquals(_data.Thumb, _thumbRef))
            {
                ReleaseImage();
                _thumbRef = _data.Thumb;
                _img = MakeImage(_data.Thumb);
            }
            Invalidate();
        }

        private void ReleaseImage()
        {
            if (_img != null)
            {
                try { _img.Dispose(); } catch { }
                _img = null;
            }
        }

        private static Image MakeImage(byte[] b)
        {
            if (b == null || b.Length == 0) return null;
            try
            {
                // 必须拷一份：Image.FromStream 会持有流，而原数组还归 CoverService 所有
                byte[] copy = new byte[b.Length];
                Buffer.BlockCopy(b, 0, copy, 0, b.Length);
                return Image.FromStream(new MemoryStream(copy));
            }
            catch { return null; }
        }

        private static void FillCover(Graphics g, Image img, Rectangle r)
        {
            // 等比裁切填满：封面大多是方的，但少数是宽图，拉伸会变形
            float s = Math.Max((float)r.Width / img.Width, (float)r.Height / img.Height);
            int w = (int)Math.Round(img.Width * s);
            int h = (int)Math.Round(img.Height * s);
            int x = r.X + (r.Width - w) / 2;
            int y = r.Y + (r.Height - h) / 2;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(img, new Rectangle(x, y, w, h));
        }

        private static void Swatch(Graphics g, Rectangle r, Color c)
        {
            using (GraphicsPath p = Draw.Round(r, UiScale.S(3)))
            {
                using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
                using (Pen pen = new Pen(Color.FromArgb(210, 213, 220))) g.DrawPath(pen, p);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Card);
            if (Width < 60 || Height < 60) return;

            Rectangle box = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Draw.Round(box, UiScale.S(6)))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(250, 251, 253))) g.FillPath(b, p);
                using (Pen pen = new Pen(Theme.Border)) g.DrawPath(pen, p);
            }

            int pad = UiScale.S(14);
            int side = UiScale.S(72);
            int oy = Math.Max(pad, (Height - side) / 2);
            Rectangle coverR = new Rectangle(pad, oy, side, side);

            using (GraphicsPath cp = Draw.Round(coverR, UiScale.S(4)))
            {
                if (_img != null)
                {
                    g.SetClip(cp);
                    FillCover(g, _img, coverR);
                    g.ResetClip();
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(238, 240, 244))) g.FillPath(b, cp);
                    TextRenderer.DrawText(g, "无封面", _fontTag, coverR, Theme.TextSub,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                using (Pen pen = new Pen(Theme.Border)) g.DrawPath(pen, cp);
            }

            // 左栏放曲名和一句状态，宽度固定，剩下的都归右边那把键盘
            int lw = UiScale.S(292);
            int tx = coverR.Right + UiScale.S(14);
            int tw = Math.Max(UiScale.S(60), lw - (tx - pad));

            string title = _data != null ? _data.Track : "还没有在播放的歌曲";
            TextRenderer.DrawText(g, title, _fontTitle,
                new Rectangle(tx, oy + UiScale.S(2), tw, UiScale.S(22)), Theme.Text,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);

            string state;
            if (!_running) state = "主灯没开（下面两个开关都关着）";
            else if (_data == null) state = "主灯已接管，等一首歌开始播放";
            else state = "正在跟随这首歌";
            TextRenderer.DrawText(g, state, _fontBody,
                new Rectangle(tx, oy + UiScale.S(26), tw, UiScale.S(20)),
                _data != null && _running ? Theme.Success : Theme.TextSub,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);

            // 右栏：15 段柱状，柱高跟 RhythmEngine 的实时柱值走，颜色用主灯色
            int sx = pad + lw + UiScale.S(18);
            int sw = UiScale.S(72);
            Rectangle swR = new Rectangle(sx, oy, sw, sw);
            Swatch(g, swR, _data != null
                ? Color.FromArgb(_data.SR, _data.SG, _data.SB)
                : Color.FromArgb(238, 240, 244));

            string line1 = _data != null ? "主题色 #" + Hex2(_data.SR, _data.SG, _data.SB) : "主题色 —";
            int ty = swR.Bottom + UiScale.S(8);
            TextRenderer.DrawText(g, line1, _fontTag,
                new Rectangle(sx, ty, UiScale.S(160), UiScale.S(16)), Theme.TextSub,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix);

            int bx = sx + UiScale.S(170);
            int bw = Width - bx - pad;
            if (bw < UiScale.S(90)) return;
            PaintBars(g, new Rectangle(bx, pad, bw, Height - pad * 2));
        }

        private static string Hex2(int r, int g, int b)
        {
            return r.ToString("X2") + g.ToString("X2") + b.ToString("X2");
        }

        // 15 段柱状图：柱高 = 该段当前柱值（0~4 档），颜色用主灯色。
        // 真机主灯的段值本来就是亮度档，所以柱子越高颜色越亮，这就是灯在跳的样子。
        private void PaintBars(Graphics g, Rectangle r)
        {
            Color lamp = (_lr + _lg + _lb) > 0 ? Color.FromArgb(_lr, _lg, _lb) : Color.FromArgb(122, 126, 138);
            float dim = _lum <= 0 ? 0f : (0.42f + 0.145f * _lum);

            // 深色槽：灯要放在暗处才看得出在亮，浅灰底上白柱就是一片灰
            using (GraphicsPath p = Draw.Round(r, UiScale.S(7)))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(24, 26, 32))) g.FillPath(b, p);

            int n = 15;
            int gap = UiScale.S(4);
            int inX = UiScale.S(9), inY = UiScale.S(11);
            int innerW = r.Width - inX * 2;
            int innerH = r.Height - inY * 2;
            int cw = (innerW - gap * (n - 1)) / n;
            if (cw < 3 || innerH < 24) return;

            // 4 档分隔线：一眼能看出某段是第几档，而不是一团高度
            for (int lv = 1; lv <= 3; lv++)
            {
                int y = r.Bottom - inY - innerH * lv / 4;
                using (Pen pen = new Pen(Color.FromArgb(48, 52, 62))) g.DrawLine(pen, r.X + inX, y, r.Right - inX, y);
            }

            for (int i = 0; i < n; i++)
            {
                int bar = (_bars != null && i < _bars.Length) ? _bars[i] : 0;
                if (bar < 0) bar = 0;
                if (bar > 4) bar = 4;

                // 每段先画一条轨道：安静段落柱值是 0，不给轨道就只剩一片空黑，看不出有 15 段
                Rectangle track = new Rectangle(r.X + inX + i * (cw + gap), r.Y + inY, cw, innerH);
                using (GraphicsPath tp = Draw.Round(track, UiScale.S(3)))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(36, 39, 46))) g.FillPath(b, tp);

                int h = innerH * bar / 4;
                if (h < 2) continue;

                Rectangle cell = new Rectangle(r.X + inX + i * (cw + gap), r.Bottom - inY - h, cw, h);
                float f = dim * (0.80f + 0.05f * bar);
                if (f > 1f) f = 1f;
                Color c = Color.FromArgb((int)(lamp.R * f), (int)(lamp.G * f), (int)(lamp.B * f));

                // 一圈淡光，让它看着像亮着的灯而不是贴上去的色条
                using (GraphicsPath hp = Draw.Round(Rectangle.Inflate(cell, UiScale.S(2), UiScale.S(2)), UiScale.S(6)))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(36, c))) g.FillPath(b, hp);
                using (GraphicsPath cp = Draw.Round(cell, UiScale.S(4)))
                using (LinearGradientBrush lb = new LinearGradientBrush(
                    cell, Tint(c, 1.04f), Tint(c, 0.84f), LinearGradientMode.Vertical))
                {
                    g.FillPath(lb, cp);
                }
            }
        }

        private static Color Tint(Color c, float k)
        {
            return Color.FromArgb(
                Math.Min(255, (int)(c.R * k)),
                Math.Min(255, (int)(c.G * k)),
                Math.Min(255, (int)(c.B * k)));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseImage();
                try { _fontTitle.Dispose(); } catch { }
                try { _fontBody.Dispose(); } catch { }
                try { _fontTag.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
