using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SnapHost
{
    /// <summary>Driver mode + device + buffer selection dialog (localised zh/en).</summary>
    internal sealed class AudioSettingsForm : Form
    {
        [System.Runtime.InteropServices.DllImport("user32")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("gdi32")]
        private static extern int GetDeviceCaps(IntPtr hdc, int index);
        [System.Runtime.InteropServices.DllImport("user32")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

        /// <summary>The host runs DPI aware, so the dialog has to scale itself explicitly.</summary>
        private static float SystemScale()
        {
            try
            {
                IntPtr dc = GetDC(IntPtr.Zero);
                if (dc == IntPtr.Zero) return 1f;
                int dpi = GetDeviceCaps(dc, 88); // LOGPIXELSY
                ReleaseDC(IntPtr.Zero, dc);
                if (dpi < 96) return 1f;
                return dpi / 96f;
            }
            catch { return 1f; }
        }

        public int Mode;
        public string CaptureDeviceId;
        public string RenderDeviceId;
        public string AsioDriver;
        public int BlockFrames;
        public int SampleRate;

        private ComboBox modeCombo;
        private ComboBox captureCombo;
        private ComboBox renderCombo;
        private ComboBox asioCombo;
        private ComboBox blockCombo;
        private ComboBox rateCombo;
        private Button asioPanelButton;
        private Label hint;
        private Label captureLabel;
        private Label renderLabel;
        private Label asioLabel;

        private List<AudioDeviceInfo> captures = new List<AudioDeviceInfo>();
        private List<AudioDeviceInfo> renders = new List<AudioDeviceInfo>();
        private List<string> asioNames = new List<string>();

        private readonly float uiScale;

        private int S(int v) { return (int)Math.Round(v * uiScale); }
        private void B(Control c, int x, int y, int w, int h) { c.SetBounds(S(x), S(y), S(w), S(h)); }

        public AudioSettingsForm(AppSettings current)
        {
            uiScale = SystemScale();

            Text = L.T("音频设置", "Audio Settings");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(680), S(372));
            BackColor = Color.FromArgb(243, 243, 243);
            if (uiScale > 1.01f) Font = new Font(Font.FontFamily, 9f * uiScale);

            Label l0 = new Label();
            l0.Text = L.T("驱动模式:", "Driver mode:");
            B(l0, 16, 18, 200, 20);
            modeCombo = new ComboBox();
            modeCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            B(modeCombo, 220, 14, 440, 24);
            modeCombo.Items.Add(L.T("WASAPI 共享模式（兼容性最好，延迟最高）", "WASAPI shared (most compatible, higher latency)"));
            modeCombo.Items.Add(L.T("WASAPI 独占模式（低延迟，独占声卡）", "WASAPI exclusive (low latency, takes the device)"));
            modeCombo.Items.Add(L.T("ASIO（最低延迟，推荐录音声卡）", "ASIO (lowest latency, for audio interfaces)"));

            captureLabel = new Label();
            captureLabel.Text = L.T("输入 (Input):", "Input:");
            B(captureLabel, 16, 56, 200, 20);
            captureCombo = new ComboBox();
            captureCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            B(captureCombo, 220, 52, 440, 24);

            renderLabel = new Label();
            renderLabel.Text = L.T("输出 (Output):", "Output:");
            B(renderLabel, 16, 92, 200, 20);
            renderCombo = new ComboBox();
            renderCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            B(renderCombo, 220, 88, 440, 24);

            asioLabel = new Label();
            asioLabel.Text = L.T("ASIO 驱动:", "ASIO driver:");
            B(asioLabel, 16, 56, 200, 20);
            asioCombo = new ComboBox();
            asioCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            B(asioCombo, 220, 52, 290, 24);
            asioPanelButton = new Button();
            asioPanelButton.Text = L.T("控制面板...", "Control panel...");
            B(asioPanelButton, 516, 51, 144, 26);
            asioPanelButton.Click += delegate { OpenAsioPanel(); };

            Label l3 = new Label();
            l3.Text = L.T("缓冲 (Buffer, 帧):", "Buffer (frames):");
            B(l3, 16, 128, 200, 20);
            blockCombo = new ComboBox();
            blockCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            B(blockCombo, 220, 124, 120, 24);
            blockCombo.Items.AddRange(new object[] { 32, 64, 128, 192, 256, 384, 512, 1024 });

            Label l4 = new Label();
            l4.Text = L.T("采样率 (Hz):", "Sample rate (Hz):");
            B(l4, 16, 164, 200, 20);
            rateCombo = new ComboBox();
            rateCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            B(rateCombo, 220, 160, 120, 24);
            rateCombo.Items.AddRange(new object[] { 44100, 48000, 88200, 96000 });

            hint = new Label();
            B(hint, 16, 198, 644, 116);
            hint.ForeColor = Color.DimGray;

            Button ok = new Button();
            ok.Text = L.T("确定", "OK");
            B(ok, 444, 326, 96, 30);
            ok.DialogResult = DialogResult.OK;
            ok.Click += delegate { Commit(); };

            Button cancel = new Button();
            cancel.Text = L.T("取消", "Cancel");
            B(cancel, 552, 326, 96, 30);
            cancel.DialogResult = DialogResult.Cancel;

            Controls.Add(l0);
            Controls.Add(modeCombo);
            Controls.Add(captureLabel);
            Controls.Add(captureCombo);
            Controls.Add(renderLabel);
            Controls.Add(renderCombo);
            Controls.Add(asioLabel);
            Controls.Add(asioCombo);
            Controls.Add(asioPanelButton);
            Controls.Add(l3);
            Controls.Add(blockCombo);
            Controls.Add(l4);
            Controls.Add(rateCombo);
            Controls.Add(hint);
            Controls.Add(ok);
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;

            modeCombo.SelectedIndexChanged += delegate { ApplyModeUi(); };
            modeCombo.SelectedIndex = Math.Max(0, Math.Min(2, current.Mode));

            LoadWasapiDevices(current);
            LoadAsioDrivers(current);
            ApplyModeUi();
            SelectBlock(current.BlockFrames);
            SelectRate(current.SampleRate);
        }

        private void SelectBlock(int block)
        {
            int i = blockCombo.Items.IndexOf(block);
            blockCombo.SelectedIndex = i >= 0 ? i : blockCombo.Items.IndexOf(256);
        }

        private void SelectRate(int rate)
        {
            int i = rateCombo.Items.IndexOf(rate);
            rateCombo.SelectedIndex = i >= 0 ? i : rateCombo.Items.IndexOf(48000);
        }

        private void LoadWasapiDevices(AppSettings current)
        {
            try { renders = new List<AudioDeviceInfo>(WasapiEngine.GetDevices(false)); }
            catch { renders = new List<AudioDeviceInfo>(); }
            try { captures = new List<AudioDeviceInfo>(WasapiEngine.GetDevices(true)); }
            catch { captures = new List<AudioDeviceInfo>(); }

            captureCombo.Items.Clear();
            captureCombo.Items.Add(L.T("(无输入 / 仅输出)", "(no input / output only)"));
            foreach (AudioDeviceInfo d in captures) captureCombo.Items.Add(d.Name);

            renderCombo.Items.Clear();
            foreach (AudioDeviceInfo d in renders) renderCombo.Items.Add(d.Name);

            string defCap = SafeDefault(true);
            string defRen = SafeDefault(false);

            int ci = 0;
            for (int i = 0; i < captures.Count; i++)
                if (captures[i].Id == current.CaptureDeviceId ||
                    (current.CaptureDeviceId.Length == 0 && captures[i].Id == defCap)) ci = i + 1;
            if (captureCombo.Items.Count > 0) captureCombo.SelectedIndex = ci;

            int ri = 0;
            for (int i = 0; i < renders.Count; i++)
                if (renders[i].Id == current.RenderDeviceId ||
                    (current.RenderDeviceId.Length == 0 && renders[i].Id == defRen)) ri = i;
            if (renderCombo.Items.Count > 0) renderCombo.SelectedIndex = ri;
        }

        private static string SafeDefault(bool capture)
        {
            try { return WasapiEngine.GetDefaultDeviceId(capture); }
            catch { return null; }
        }

        private void LoadAsioDrivers(AppSettings current)
        {
            asioNames.Clear();
            asioCombo.Items.Clear();
#if HAVE_ASIO
            try
            {
                AsioDriverInfo[] drivers = AsioEngine.GetDrivers();
                foreach (AsioDriverInfo d in drivers)
                {
                    asioNames.Add(d.Name);
                    asioCombo.Items.Add(d.Name);
                }
            }
            catch { }
#endif
            if (asioNames.Count == 0)
            {
                asioNames.Add(L.T("(未检测到 ASIO 驱动)", "(no ASIO driver found)"));
                asioCombo.Items.Add(asioNames[0]);
                asioCombo.SelectedIndex = 0;
                asioCombo.Enabled = false;
                asioPanelButton.Enabled = false;
                return;
            }

            int sel = asioNames.IndexOf(current.AsioDriver);
            if (sel < 0)
            {
                // Prefer the USB flavour of a Focusrite-style driver over a Thunderbolt one.
                int bestScore = -1;
                sel = 0;
                for (int i = 0; i < asioNames.Count; i++)
                {
                    string n = asioNames[i];
                    int score = 0;
                    if (n.IndexOf("Focusrite USB", StringComparison.OrdinalIgnoreCase) >= 0) score = 3;
                    else if (n.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0) score = 2;
                    else if (n.IndexOf("Focusrite", StringComparison.OrdinalIgnoreCase) >= 0) score = 1;
                    if (score > bestScore) { bestScore = score; sel = i; }
                }
            }
            asioCombo.SelectedIndex = sel;
        }

        private void ApplyModeUi()
        {
            int mode = modeCombo.SelectedIndex;
            bool wasapi = mode != 2;
            captureLabel.Visible = wasapi;
            captureCombo.Visible = wasapi;
            renderLabel.Visible = wasapi;
            renderCombo.Visible = wasapi;
            asioLabel.Visible = !wasapi;
            asioCombo.Visible = !wasapi;
            asioPanelButton.Visible = !wasapi;

            if (wasapi)
            {
                hint.Text = mode == 0
                    ? L.T("WASAPI 共享模式：与其他程序共用声卡，延迟约 15-31 ms（缓冲 64-256 帧）。\r\n兼容性最好，缓冲越小延迟越低，但更容易出现爆音。",
                          "WASAPI shared: the device is shared with every other application, ~15-31 ms (64-256 frames).\r\nMost compatible; smaller buffers lower latency but are more prone to dropouts.")
                    : L.T("WASAPI 独占模式：直接占用声卡，延迟约 5-10 ms。\r\n需要 Windows「声音设置 → 设备属性 → 高级 → 允许应用程序独占控制此设备」已启用；\r\n部分专业声卡（如 Focusrite）的 WASAPI 端点不支持独占。",
                          "WASAPI exclusive: takes the device directly, ~5-10 ms.\r\nRequires Settings > System > Sound > device > Advanced > Allow applications to take exclusive control;\r\nsome audio interfaces (Focusrite among them) never expose WASAPI exclusive.");
            }
            else
            {
                hint.Text = L.T("ASIO：绕过 Windows 混音器，延迟最低，吉他实时监听推荐。\r\nASIO 的缓冲由驱动决定（这里设的缓冲只是建议值），点「控制面板...」可改驱动缓冲。\r\n注意：ASIO 会独占声卡，浏览器/播放器将无法同时出声。",
                                "ASIO: bypasses the Windows mixer, lowest latency, best for live guitar monitoring.\r\nThe buffer is decided by the driver (the value here is only a request); use \"Control panel...\" to change it.\r\nNote: ASIO takes the device exclusively - browsers and players go silent.");
            }
        }

        private void OpenAsioPanel()
        {
#if HAVE_ASIO
            try
            {
                AsioDriverInfo[] drivers = AsioEngine.GetDrivers();
                int idx = asioCombo.SelectedIndex;
                if (idx < 0 || idx >= drivers.Length) return;
                string err;
                if (!AsioBackend.OpenControlPanel(drivers[idx].Name, out err))
                    MessageBox.Show(this, L.T("无法打开 ASIO 控制面板:\r\n", "Could not open the ASIO control panel:\r\n") + err,
                        "ASIO", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, L.T("无法打开 ASIO 控制面板:\r\n", "Could not open the ASIO control panel:\r\n") + ex.Message,
                    "ASIO", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
#else
            MessageBox.Show(this, L.T("此版本未编译 ASIO 支持。", "This build has no ASIO support."), "ASIO");
#endif
        }

        private void Commit()
        {
            Mode = modeCombo.SelectedIndex;
            if (Mode == 2)
            {
                AsioDriver = asioCombo.SelectedIndex >= 0 && asioNames.Count > 0 ? asioNames[asioCombo.SelectedIndex] : "";
                CaptureDeviceId = "";
                RenderDeviceId = "";
            }
            else
            {
                CaptureDeviceId = captureCombo.SelectedIndex > 0 ? captures[captureCombo.SelectedIndex - 1].Id : "";
                RenderDeviceId = (renderCombo.SelectedIndex >= 0 && renders.Count > 0)
                    ? renders[renderCombo.SelectedIndex].Id : "";
                AsioDriver = asioCombo.SelectedIndex >= 0 && asioNames.Count > 0 ? asioNames[asioCombo.SelectedIndex] : "";
            }
            BlockFrames = blockCombo.SelectedItem != null ? (int)blockCombo.SelectedItem : 256;
            SampleRate = rateCombo.SelectedItem != null ? (int)rateCombo.SelectedItem : 48000;
        }
    }
}
