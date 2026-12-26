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
{    // ============================ 侧灯颜色设置 ============================
    // 灯和屏幕永远有色差（廉价 RGB LED + PWM），所以这里不追求"数值对"，
    // 而是挑完颜色立刻写到键盘上，让你盯着灯调到"看着对"为止。
    internal sealed class SideColorForm : Form
    {
        private readonly Color[] _colors = new Color[4];
        private readonly Panel[] _swatch = new Panel[4];
        private readonly Label[] _hex = new Label[4];
        private readonly Action<Color, int> _preview;
        private int _brightness;

        public Color[] Result { get { return _colors; } }
        public int ResultBrightness { get { return _brightness; } }

        public SideColorForm(Color[] current) : this(current, 3, null) { }

        public SideColorForm(Color[] current, int brightness, Action<Color, int> preview)
        {
            _preview = preview;
            _brightness = brightness < 1 ? 1 : (brightness > 5 ? 5 : brightness);

            Text = "侧灯颜色（板载1-4）";
            Font = new Font("Microsoft YaHei UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Theme.Bg;
            ClientSize = new Size(UiScale.S(392), UiScale.S(262));

            for (int i = 0; i < 4; i++) _colors[i] = (current != null && current.Length > i) ? current[i] : Color.White;

            Label tip = new Label();
            tip.Text = "挑完颜色会立刻写到键盘，盯着侧灯调，看着对就是对的。";
            tip.AutoSize = true;
            tip.ForeColor = Theme.TextSub;
            tip.Location = new Point(UiScale.S(18), UiScale.S(14));
            Controls.Add(tip);

            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                int y = UiScale.S(46 + i * 44);

                Label lb = new Label();
                lb.Text = "板载配置" + (i + 1);
                lb.AutoSize = true;
                lb.ForeColor = Theme.Text;
                lb.Location = new Point(UiScale.S(18), y + UiScale.S(6));
                Controls.Add(lb);

                Panel sw = new Panel();
                sw.Location = new Point(UiScale.S(110), y);
                sw.Size = new Size(UiScale.S(48), UiScale.S(28));
                sw.BackColor = _colors[i];
                sw.BorderStyle = BorderStyle.FixedSingle;
                sw.Cursor = Cursors.Hand;
                sw.Click += delegate { PickColor(idx); };
                _swatch[i] = sw;
                Controls.Add(sw);

                Label hex = new Label();
                hex.Text = HexOf(_colors[i]);
                hex.AutoSize = true;
                hex.ForeColor = Theme.TextSub;
                hex.Location = new Point(UiScale.S(168), y + UiScale.S(6));
                _hex[i] = hex;
                Controls.Add(hex);

                FlatButton pick = new FlatButton();
                pick.Text = "选择颜色…";
                pick.Location = new Point(UiScale.S(228), y - UiScale.S(2));
                pick.Size = new Size(UiScale.S(100), UiScale.S(32));
                pick.Click += delegate { PickColor(idx); };
                Controls.Add(pick);

                FlatButton test = new FlatButton();
                test.Text = "试色";
                test.Location = new Point(UiScale.S(334), y - UiScale.S(2));
                test.Size = new Size(UiScale.S(44), UiScale.S(32));
                test.Click += delegate { Preview(idx, true); };
                Controls.Add(test);
            }

            // 亮度不做控件：这条灯效命令没有可用的亮度档（固件里只有 0 会压灭，
            // 1~20 之间看不出差别），按颜色比例压暗又等于"换更暗的颜色"，驱动里本来就能做。
            // 真正的亮度档在配置包里（[42]），走的是另一条命令，这里不掺假。

            FlatButton ok = new FlatButton();
            ok.Text = "确定";
            ok.Primary = true;
            ok.Location = new Point(UiScale.S(100), UiScale.S(216));
            ok.Size = new Size(UiScale.S(90), UiScale.S(32));
            ok.DialogResult = DialogResult.OK;
            FlatButton cancel = new FlatButton();
            cancel.Text = "取消";
            cancel.Location = new Point(UiScale.S(202), UiScale.S(216));
            cancel.Size = new Size(UiScale.S(90), UiScale.S(32));
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        private int _lastPreview = 0;

        private static string HexOf(Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        // idx < 0 表示沿用上一次试过的档位颜色（调亮度时用）
        private void Preview(int idx, bool showFailHint)
        {
            if (idx >= 0) _lastPreview = idx;
            if (_preview == null) return;
            Color c = _colors[_lastPreview];
            try { _preview(c, _brightness); }
            catch (Exception)
            {
                if (showFailHint) MessageBox.Show("这一下没写进键盘（设备忙或没连上），再点一次试试。", "侧灯", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void PickColor(int i)
        {
            using (ColorDialog cd = new ColorDialog())
            {
                cd.FullOpen = true;
                cd.AnyColor = true;
                cd.Color = _colors[i];
                if (cd.ShowDialog(this) != DialogResult.OK) return;
                Color c = cd.Color;
                // CMYK/命名色都可能有 alpha，灯只认 RGB，这里统一拍平成不透明
                c = Color.FromArgb(255, c.R, c.G, c.B);
                _colors[i] = c;
                _swatch[i].BackColor = c;
                _hex[i].Text = HexOf(c);
                Preview(i, true);   // 挑完立刻点灯，直接看像不像
            }
        }
    }

}
