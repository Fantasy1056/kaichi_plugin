using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace SnapHost
{
    internal sealed class MainForm : Form
    {
        private readonly object dspLock = new object();

        private Vst3Host host;
        private IAudioEngine engine;
        private AppSettings settings;
        private string pluginPath;
        private bool bypass;
        private volatile bool dspReady;
        private int paramEditLog;
        private Size? desiredClient;
        private string audioState = "";

        private Panel container;
        private Panel pluginPanel;
        private Label statusFallback;
        private ToolStrip toolStrip;
        private ToolStripButton presetButton;
        private ToolStripButton bypassButton;
        private ToolStripButton settingsButton;
        private ToolStripButton infoButton;
        private ToolStripDropDownButton languageButton;
        private StatusStrip statusStrip;
        private ToolStripStatusLabel audioLabel;
        private Timer uiTimer;

        private float peakIn, peakOut;
        private ToolStripComboBox inputGainCombo;
        private float inputGain = 1f;
        private float peakHold;     // decaying peak so a single pluck stays visible

        private static float GainFromIndex(int index)
        {
            float[] db = new float[] { -12f, -6f, 0f, 6f, 12f, 18f, 24f, 30f };
            if (index < 0 || index >= db.Length) return 1f;
            return (float)Math.Pow(10.0, db[index] / 20.0);
        }

        // ---- audio diagnostics (sampled from the audio thread, logged by the UI timer) ----
        private volatile float dbgInMin, dbgInMax, dbgInMean, dbgInRms;
        private volatile float dbgOutMin, dbgOutMax, dbgOutMean, dbgOutRms;
        private volatile float dbgIn0, dbgIn1, dbgIn2, dbgIn3;
        private volatile float dbgOut0, dbgOut1;
        private volatile float dbgIn2ChMin, dbgIn2ChMax, dbgIn2ChMean, dbgIn2ChRms;
        private volatile float dbgCh3Rms, dbgCh3Peak, dbgCh4Rms, dbgCh4Peak;
        private volatile int dbgChannels;
        private volatile int dbgBlocks;
        private int dbgLastBlocks = -1;
        private int dbgLogTick;

        public MainForm(string initialPluginPath)
        {
            settings = AppSettings.Load();
            L.Init(settings.Language);
            pluginPath = ResolvePluginPath(initialPluginPath, settings.PluginPath);

            if (settings.CrashGuard)
            {
                // The previous run died while starting the audio engine (a misbehaving
                // ASIO/exclusive driver can take the process down). Come up in the safe
                // mode instead of crashing again.
                Log("previous run died during audio start; falling back to WASAPI shared mode");
                settings.Mode = (int)AudioMode.Shared;
                settings.CrashGuard = false;
                settings.Save();
            }

            Text = "SNAP Standalone";
            BackColor = Color.FromArgb(30, 30, 30);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimumSize = new Size(640, 400);
            Icon = SystemIcons.Application;

            BuildUi();
            StartAudio();
            LoadPlugin();

            uiTimer = new Timer();
            uiTimer.Interval = 400;
            uiTimer.Tick += delegate { UpdateStatus(); };
            uiTimer.Start();
        }

        // ------------------------------------------------------------------
        // UI
        // ------------------------------------------------------------------
        private void BuildUi()
        {
            toolStrip = new ToolStrip();
            toolStrip.GripStyle = ToolStripGripStyle.Hidden;
            toolStrip.RenderMode = ToolStripRenderMode.System;
            toolStrip.BackColor = Color.FromArgb(45, 45, 48);
            toolStrip.ForeColor = Color.White;

            presetButton = new ToolStripButton(L.T("预设", "Preset"));
            presetButton.DisplayStyle = ToolStripItemDisplayStyle.Text;
            ContextMenuStrip presetMenu = new ContextMenuStrip();
            presetMenu.Items.Add(L.T("载入预设...", "Load preset..."), null, delegate { LoadPreset(); });
            presetMenu.Items.Add(L.T("保存预设...", "Save preset..."), null, delegate { SavePreset(); });
            presetMenu.Items.Add(L.T("恢复出厂参数", "Reset to default"), null, delegate { ResetPreset(); });
            presetButton.Click += delegate { presetMenu.Show(presetButton.Owner, new Point(presetButton.Bounds.Left, toolStrip.Height)); };
            toolStrip.Items.Add(presetButton);

            toolStrip.Items.Add(new ToolStripSeparator());

            bypassButton = new ToolStripButton(L.T("旁通", "Bypass"));
            bypassButton.CheckOnClick = true;
            bypassButton.DisplayStyle = ToolStripItemDisplayStyle.Text;
            bypassButton.Click += delegate { bypass = bypassButton.Checked; };
            toolStrip.Items.Add(bypassButton);

            toolStrip.Items.Add(new ToolStripSeparator());

            settingsButton = new ToolStripButton(L.T("音频设置...", "Audio Settings..."));
            settingsButton.DisplayStyle = ToolStripItemDisplayStyle.Text;
            settingsButton.Click += delegate { ShowAudioSettings(); };
            toolStrip.Items.Add(settingsButton);

            ToolStripLabel gainLabel = new ToolStripLabel(L.T("输入增益:", "Input gain:"));
            gainLabel.ForeColor = Color.Gainsboro;
            toolStrip.Items.Add(gainLabel);
            inputGainCombo = new ToolStripComboBox();
            inputGainCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            inputGainCombo.Items.AddRange(new object[] { "-12 dB", "-6 dB", "0 dB", "+6 dB", "+12 dB", "+18 dB", "+24 dB", "+30 dB" });
            inputGainCombo.SelectedIndex = 2;
            inputGainCombo.SelectedIndexChanged += delegate { inputGain = GainFromIndex(inputGainCombo.SelectedIndex); };
            toolStrip.Items.Add(inputGainCombo);

            toolStrip.Items.Add(new ToolStripSeparator());

            languageButton = new ToolStripDropDownButton(L.T("语言", "Language"));
            languageButton.DisplayStyle = ToolStripItemDisplayStyle.Text;
            string current = (settings.Language ?? "auto").ToLowerInvariant();
            ToolStripMenuItem autoItem = new ToolStripMenuItem(L.T("自动（跟随系统）", "Auto (system)"), null,
                delegate { ChangeLanguage("auto"); });
            ToolStripMenuItem zhItem = new ToolStripMenuItem("中文", null, delegate { ChangeLanguage("zh"); });
            ToolStripMenuItem enItem = new ToolStripMenuItem("English", null, delegate { ChangeLanguage("en"); });
            autoItem.Checked = current == "auto";
            zhItem.Checked = current == "zh";
            enItem.Checked = current == "en";
            languageButton.DropDownItems.Add(autoItem);
            languageButton.DropDownItems.Add(zhItem);
            languageButton.DropDownItems.Add(enItem);
            toolStrip.Items.Add(languageButton);

            infoButton = new ToolStripButton(L.T("信息", "Info"));
            infoButton.DisplayStyle = ToolStripItemDisplayStyle.Text;
            infoButton.Click += delegate { ShowInfo(); };
            toolStrip.Items.Add(infoButton);

            statusStrip = new StatusStrip();
            statusStrip.BackColor = Color.FromArgb(45, 45, 48);
            audioLabel = new ToolStripStatusLabel(L.T("音频未启动", "audio off"));
            audioLabel.ForeColor = Color.Gainsboro;
            audioLabel.Spring = true;
            audioLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusStrip.Items.Add(audioLabel);

            container = new Panel();
            container.Dock = DockStyle.Fill;
            container.BackColor = Color.FromArgb(24, 24, 24);

            pluginPanel = new Panel();
            pluginPanel.Location = new Point(0, 0);
            pluginPanel.Size = new Size(900, 600);
            pluginPanel.BackColor = Color.FromArgb(24, 24, 24);

            statusFallback = new Label();
            statusFallback.ForeColor = Color.Gainsboro;
            statusFallback.AutoSize = false;
            statusFallback.Size = new Size(900, 600);
            statusFallback.TextAlign = ContentAlignment.MiddleCenter;
            statusFallback.Text = L.T("正在加载插件...", "Loading plug-in...");
            statusFallback.Visible = false;
            pluginPanel.Controls.Add(statusFallback);

            container.Controls.Add(pluginPanel);
            Controls.Add(container);
            Controls.Add(toolStrip);
            Controls.Add(statusStrip);
        }

        private void ChangeLanguage(string mode)
        {
            settings.Language = mode;
            settings.Save();

            bool newChinese = string.Equals(mode, "zh", StringComparison.OrdinalIgnoreCase) ||
                              (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase) && L.IsChineseSystem());
            if (newChinese == L.Chinese) return;   // nothing visible changes

            // The plug-in editor cannot be re-created in place, so restart the host.
            Application.Restart();
        }

        private void CenterPluginPanel()
        {
            int w = container.ClientSize.Width;
            int h = container.ClientSize.Height;
            pluginPanel.Location = new Point(Math.Max(0, (w - pluginPanel.Width) / 2), Math.Max(0, (h - pluginPanel.Height) / 2));
        }

        // ------------------------------------------------------------------
        // Startup
        // ------------------------------------------------------------------
        /// <summary>
        /// Finds the plug-in. The "root" folder is the one holding the executable, so the
        /// expected layout is simply:
        ///     SNAP Standalone.exe
        ///     SNAP_v1.2.4_Windows.vst3      &lt;- drop the plug-in next to the exe
        /// </summary>
        private static string ResolvePluginPath(string explicitPath, string savedPath)
        {
            string root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');

            List<string> candidates = new List<string>();
            if (!string.IsNullOrEmpty(explicitPath)) candidates.Add(explicitPath);

            // 1) the program's own root folder (this is the supported layout)
            candidates.Add(Path.Combine(root, "SNAP_v1.2.4_Windows.vst3"));
            candidates.Add(Path.Combine(root, "SNAP.vst3"));
            candidates.Add(Path.Combine(root, @"SNAP.vst3\Contents\x86_64-win\SNAP.vst3"));

            // 2) a plug-in path remembered from a previous run
            if (!string.IsNullOrEmpty(savedPath)) candidates.Add(savedPath);
            string parent = Path.GetDirectoryName(root);
            if (!string.IsNullOrEmpty(parent))
            {
                candidates.Add(Path.Combine(parent, "SNAP_v1.2.4_Windows.vst3"));
                candidates.Add(Path.Combine(parent, @"test\SNAP.vst3\Contents\x86_64-win\SNAP.vst3"));
                candidates.Add(Path.Combine(parent, @"SNAP.vst3\Contents\x86_64-win\SNAP.vst3"));
            }

            foreach (string c in candidates)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            }

            // nothing found: report where the plug-in is expected to be
            return Path.Combine(root, "SNAP_v1.2.4_Windows.vst3");
        }

        private void LoadPlugin()
        {
            double rate = engine != null && engine.SampleRate > 0 ? engine.SampleRate : settings.SampleRate;
            int block = engine != null && engine.BlockFrames > 0 ? engine.BlockFrames : settings.BlockFrames;

            host = new Vst3Host();
            Log("plugin path: " + pluginPath);
            if (!host.Load(pluginPath, block, rate))
            {
                string msg = L.T("无法加载插件：", "Could not load the plug-in:") + "\r\n" + pluginPath + "\r\n\r\n"
                           + L.T("请把 SNAP_v1.2.4_Windows.vst3 放到程序所在的根目录（与 exe 同一层）。",
                                 "Put SNAP_v1.2.4_Windows.vst3 into the program's root folder (next to the exe).")
                           + "\r\n\r\n" + (host.LastError ?? "unknown error");
                Log("Load failed: " + host.LastError);
                ShowFallback(msg);
                return;
            }
            Log("loaded ok: " + host.PluginName + " " + host.Version + " sdk=" + host.SdkVersion
                + " rate=" + rate + " block=" + block + " mode=" + ((AudioMode)settings.Mode) + " lang=" + (L.Chinese ? "zh" : "en"));

            if (host.CreateView(pluginPanel.Handle))
            {
                statusFallback.Visible = false;
                Log("view attached: " + host.ViewWidth + "x" + host.ViewHeight);
                pluginPanel.Size = new Size(host.ViewWidth, host.ViewHeight);
                ApplyWindowSize();
                host.ViewResized += delegate(int w, int h)
                {
                    Log("view resize request: " + w + "x" + h);
                    if (w > 20 && h > 20)
                    {
                        pluginPanel.Size = new Size(w, h);
                        ApplyWindowSize();
                    }
                };
            }
            else
            {
                Log("CreateView failed: " + host.LastError);
                ShowFallback(L.T("插件已加载，但无法创建它的界面。", "The plug-in loaded but its editor could not be created.")
                             + "\r\n" + (host.LastError ?? ""));
            }

            dspReady = true;
            host.ParameterChanged += delegate(uint id, double value)
            {
                if (paramEditLog < 25)
                {
                    paramEditLog++;
                    string title = "";
                    for (int i = 0; i < host.Parameters.Count; i++)
                        if (host.Parameters[i].Id == id) { title = host.Parameters[i].Title; break; }
                    Log("gui param edit: id=" + id + " '" + title + "' = " + value.ToString("0.000"));
                }
            };
            UpdateStatus();
        }

        private static void Log(string message)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.log");
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + "\r\n");
            }
            catch { }
        }

        private void ShowFallback(string message)
        {
            statusFallback.Visible = true;
            statusFallback.Text = message;
            statusFallback.Size = new Size(Math.Max(500, container.ClientSize.Width), Math.Max(300, container.ClientSize.Height));
            statusFallback.BringToFront();
            statusFallback.ForeColor = Color.LightSalmon;
        }

        private void ApplyWindowSize()
        {
            Size want = new Size(pluginPanel.Width, pluginPanel.Height + toolStrip.Height + statusStrip.Height);
            desiredClient = want;
            ClientSize = want;
            CenterPluginPanel();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (desiredClient.HasValue)
            {
                ClientSize = desiredClient.Value;
                CenterPluginPanel();
            }
        }

        // ------------------------------------------------------------------
        // Audio
        // ------------------------------------------------------------------
        private void StartAudio()
        {
            string error;
            engine = AudioEngineFactory.Create(settings, out error);
            if (engine == null)
            {
                audioState = L.T("音频不可用：", "audio unavailable: ") + (error ?? "unknown");
                Log(audioState);
                return;
            }

            try
            {
                settings.CrashGuard = true;
                settings.Save();
                bool ok = engine.Start(settings.SampleRate, settings.BlockFrames, OnAudio);
                if (!ok)
                {
                    audioState = engine.Describe + L.T(" 启动失败：", " failed: ") + (engine.LastError ?? "unknown");
                    Log(audioState);
                    try { engine.Dispose(); } catch { }
                    engine = null;
                    settings.CrashGuard = false;
                    settings.Save();
                    return;
                }
                settings.CrashGuard = false;
                settings.Save();
                audioState = engine.Describe;
                Log("audio started: " + engine.Describe + " " + engine.SampleRate + " Hz / " + engine.BlockFrames + " frames");
            }
            catch (Exception ex)
            {
                audioState = L.T("音频不可用：", "audio unavailable: ") + ex.Message;
                Log(audioState);
                engine = null;
                settings.CrashGuard = false;
                settings.Save();
            }
        }

        private void StopAudio()
        {
            if (engine == null) return;
            try { engine.Stop(); } catch { }
            try { engine.Dispose(); } catch { }
            engine = null;
        }

        private void OnAudio(float[][] input, float[][] output, int frames)
        {
            if (!dspReady || host == null || bypass)
            {
                CopyInput(input, output, frames);
                return;
            }
            float g = inputGain;
            if (g != 1f)
            {
                for (int c = 0; c < input.Length; c++)
                {
                    float[] ch = input[c];
                    int n = Math.Min(frames, ch.Length);
                    for (int i = 0; i < n; i++) ch[i] *= g;
                }
            }
            lock (dspLock)
            {
                try { host.Process(input, output, frames); }
                catch { CopyInput(input, output, frames); }
            }

            float pi = 0f, po = 0f;
            for (int c = 0; c < input.Length; c++)
                for (int i = 0; i < frames; i++)
                {
                    float v = input[c][i];
                    if (v < 0) v = -v;
                    if (v > pi) pi = v;
                }
            for (int c = 0; c < output.Length; c++)
                for (int i = 0; i < frames; i++)
                {
                    float v = output[c][i];
                    if (v < 0) v = -v;
                    if (v > po) po = v;
                }
            peakIn = pi;
            peakOut = po;
            if (pi > peakHold) peakHold = pi;

            // diagnostics: what does the plug-in actually receive / return?
            if (input.Length > 0 && input[0] != null && frames > 0)
            {
                float lo = float.MaxValue, hi = float.MinValue, sum = 0f, sq = 0f;
                int n = Math.Min(frames, input[0].Length);
                for (int i = 0; i < n; i++)
                {
                    float v = input[0][i];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                    sum += v;
                    sq += v * v;
                }
                dbgInMin = lo; dbgInMax = hi;
                dbgInMean = n > 0 ? sum / n : 0f;
                dbgInRms = n > 0 ? (float)Math.Sqrt(sq / n) : 0f;
                if (n > 3) { dbgIn0 = input[0][0]; dbgIn1 = input[0][1]; dbgIn2 = input[0][2]; dbgIn3 = input[0][3]; }
            }
            // channel 1 gets its own stats so a guitar on input 2 cannot hide behind a silent channel 0
            if (input.Length > 1 && input[1] != null && frames > 0)
            {
                float lo = float.MaxValue, hi = float.MinValue, sum = 0f, sq = 0f;
                int n = Math.Min(frames, input[1].Length);
                for (int i = 0; i < n; i++)
                {
                    float v = input[1][i];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                    sum += v;
                    sq += v * v;
                }
                dbgIn2ChMin = lo; dbgIn2ChMax = hi;
                dbgIn2ChMean = n > 0 ? sum / n : 0f;
                dbgIn2ChRms = n > 0 ? (float)Math.Sqrt(sq / n) : 0f;
            }
            if (input.Length > 2 && input[2] != null && frames > 0)
            {
                int n = Math.Min(frames, input[2].Length);
                float sq = 0f, pk = 0f;
                for (int i = 0; i < n; i++) { float v = input[2][i]; sq += v * v; if (Math.Abs(v) > pk) pk = Math.Abs(v); }
                dbgCh3Rms = n > 0 ? (float)Math.Sqrt(sq / n) : 0f;
                dbgCh3Peak = pk;
            }
            if (input.Length > 3 && input[3] != null && frames > 0)
            {
                int n = Math.Min(frames, input[3].Length);
                float sq = 0f, pk = 0f;
                for (int i = 0; i < n; i++) { float v = input[3][i]; sq += v * v; if (Math.Abs(v) > pk) pk = Math.Abs(v); }
                dbgCh4Rms = n > 0 ? (float)Math.Sqrt(sq / n) : 0f;
                dbgCh4Peak = pk;
            }
            dbgChannels = input.Length;
            if (output.Length > 0 && output[0] != null && frames > 0)
            {
                float lo = float.MaxValue, hi = float.MinValue, sum = 0f, sq = 0f;
                int n = Math.Min(frames, output[0].Length);
                for (int i = 0; i < n; i++)
                {
                    float v = output[0][i];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                    sum += v;
                    sq += v * v;
                }
                dbgOutMin = lo; dbgOutMax = hi;
                dbgOutMean = n > 0 ? sum / n : 0f;
                dbgOutRms = n > 0 ? (float)Math.Sqrt(sq / n) : 0f;
                if (n > 1) { dbgOut0 = output[0][0]; dbgOut1 = output[0][1]; }
            }
            dbgBlocks++;
        }

        private static void CopyInput(float[][] input, float[][] output, int frames)
        {
            for (int c = 0; c < output.Length; c++)
            {
                float[] dst = output[c];
                float[] src = input.Length > 0 ? input[Math.Min(c, input.Length - 1)] : null;
                if (src == null) { Array.Clear(dst, 0, frames); continue; }
                int n = Math.Min(frames, Math.Min(dst.Length, src.Length));
                Array.Copy(src, dst, n);
                for (int i = n; i < frames; i++) dst[i] = 0f;
            }
        }

        // ------------------------------------------------------------------
        // Commands
        // ------------------------------------------------------------------
        private void LoadPreset()
        {
            if (host == null) return;
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = L.T("载入 SNAP 预设", "Load SNAP preset");
                dlg.Filter = L.T("SNAP 预设 (*.snappreset)|*.snappreset|所有文件 (*.*)|*.*",
                                 "SNAP preset (*.snappreset)|*.snappreset|All files (*.*)|*.*");
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    byte[] data = File.ReadAllBytes(dlg.FileName);
                    lock (dspLock)
                    {
                        if (!host.RestoreState(data)) throw new Exception(host.LastError ?? "unknown");
                    }
                    Text = "SNAP Standalone - " + Path.GetFileName(dlg.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, L.T("载入预设失败：\r\n", "Could not load the preset:\r\n") + ex.Message,
                        "SNAP Standalone", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void SavePreset()
        {
            if (host == null) return;
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Title = L.T("保存 SNAP 预设", "Save SNAP preset");
                dlg.Filter = L.T("SNAP 预设 (*.snappreset)|*.snappreset|所有文件 (*.*)|*.*",
                                 "SNAP preset (*.snappreset)|*.snappreset|All files (*.*)|*.*");
                dlg.FileName = "MyTone.snappreset";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    byte[] data;
                    lock (dspLock) { data = host.SaveState(); }
                    File.WriteAllBytes(dlg.FileName, data);
                    Text = "SNAP Standalone - " + Path.GetFileName(dlg.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, L.T("保存预设失败：\r\n", "Could not save the preset:\r\n") + ex.Message,
                        "SNAP Standalone", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void ResetPreset()
        {
            if (host == null) return;
            try
            {
                lock (dspLock)
                {
                    for (int i = 0; i < host.Parameters.Count; i++)
                        host.SetParamNormalized(host.Parameters[i].Id, host.Parameters[i].DefaultValue);
                }
                Text = "SNAP Standalone";
            }
            catch { }
        }

        private void ShowAudioSettings()
        {
            using (AudioSettingsForm f = new AudioSettingsForm(settings))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;

                dspReady = false;
                StopAudio();
                if (host != null) { try { host.Dispose(); } catch { } host = null; }

                settings.Mode = f.Mode;
                settings.CaptureDeviceId = f.CaptureDeviceId;
                settings.RenderDeviceId = f.RenderDeviceId;
                settings.AsioDriver = f.AsioDriver;
                settings.BlockFrames = f.BlockFrames;
                settings.SampleRate = f.SampleRate;
                settings.PluginPath = pluginPath;
                settings.Save();

                StartAudio();
                LoadPlugin();

                if (engine == null)
                    MessageBox.Show(this,
                        L.T("音频引擎启动失败：\r\n", "The audio engine failed to start:\r\n") + audioState + "\r\n\r\n" +
                        L.T("提示：切换模式前请确认没有其他程序（DAW、浏览器）占用该声卡。",
                            "Tip: make sure no other application (DAW, browser) is holding the audio device."),
                        "SNAP Standalone", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowInfo()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("SNAP Standalone host");
            sb.AppendLine();
            sb.AppendLine(L.T("插件: ", "Plug-in: ") + pluginPath);
            if (host != null && host.Parameters != null)
            {
                sb.AppendLine(L.T("名称: ", "Name: ") + host.PluginName);
                sb.AppendLine(L.T("厂商: ", "Vendor: ") + host.Vendor);
                sb.AppendLine(L.T("版本: ", "Version: ") + host.Version);
                sb.AppendLine(L.T("SDK:  ", "SDK:     ") + host.SdkVersion);
                sb.AppendLine(L.T("通道: 输入 " + host.InputChannels + " 路，输出 " + host.OutputChannels + " 路",
                                  "Buses:   in " + host.InputChannels + " ch, out " + host.OutputChannels + " ch"));
                sb.AppendLine(L.T("延迟: ", "Latency: ") + host.LatencySamples + L.T(" 采样", " samples"));
                sb.AppendLine(L.T("参数数量: ", "Parameters: ") + host.Parameters.Count);
                sb.AppendLine(L.T("处理块: ", "Block:   ") + host.MaxBlockSize + L.T(" 帧 @ ", " frames @ ")
                              + host.SampleRate.ToString("0") + " Hz");
            }
            sb.AppendLine();
            sb.AppendLine(L.T("驱动模式: ", "Driver mode: ") + ModeName((AudioMode)settings.Mode));
            sb.AppendLine(L.T("音频: ", "Audio: ") + audioState);
            if (engine != null) sb.AppendLine(L.T("引擎: ", "Engine: ") + engine.Describe);
            sb.AppendLine(L.T("界面语言: ", "UI language: ") + (L.Chinese ? "中文" : "English")
                          + L.T("（可在工具栏「语言」切换）", " (switch it in the toolbar)"));
            MessageBox.Show(this, sb.ToString(), "SNAP Standalone", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static string ModeName(AudioMode mode)
        {
            if (mode == AudioMode.Exclusive) return L.T("WASAPI 独占", "WASAPI exclusive");
            if (mode == AudioMode.Asio) return "ASIO";
            return L.T("WASAPI 共享", "WASAPI shared");
        }

        // ------------------------------------------------------------------
        // Status + teardown
        // ------------------------------------------------------------------
        private void UpdateStatus()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(ModeName((AudioMode)settings.Mode));
            if (host != null)
            {
                sb.Append("   |   " + (host.SampleRate / 1000.0).ToString("0.#") + " kHz");
                sb.Append("   |   " + host.MaxBlockSize + L.T(" 帧", " frames"));
            }
            if (engine != null && engine.SampleRate > 0 && engine.LatencySamples > 0)
            {
                double ms = 1000.0 * engine.LatencySamples / engine.SampleRate;
                sb.Append("   |   ≈" + ms.ToString("0.0") + " ms");
            }
            if (engine != null)
            {
                double inDb = ToDb(peakIn);
                sb.Append("   |   " + L.T("输入 ", "in ") + inDb.ToString("0") + " dB");
                if (peakHold > 1e-4f) sb.Append(" (pk " + ToDb(peakHold).ToString("0") + ")");
                else if (inDb < -50) sb.Append(L.T("  无输入信号?", "  no input?"));
                sb.Append(L.T("   输出 ", "   out ") + ToDb(peakOut).ToString("0") + " dB");
                sb.Append("   |   CPU " + engine.CpuLoadPercent.ToString("0") + "%");
            }
            else if (audioState != null && audioState.Length > 0)
            {
                sb.Append("   |   " + audioState);
            }
            if (host != null) sb.Append("   |   " + host.Parameters.Count + L.T(" 个参数", " params"));
            peakHold *= 0.97f;   // ~1.5 dB per tick decay
            audioLabel.Text = sb.ToString();
            audioLabel.ForeColor = engine != null ? Color.Gainsboro : Color.LightSalmon;

            if (engine != null && dbgBlocks != dbgLastBlocks)
            {
                dbgLogTick++;
                if (dbgLogTick >= 5)
                {
                    dbgLogTick = 0;
                    dbgLastBlocks = dbgBlocks;
                    Log(string.Format(
                        "audio diag: blocks={0} IN[min={1:0.000000} max={2:0.000000} mean={3:0.000000} rms={4:0.000000} s0={5:0.000000} s1={6:0.000000} s2={7:0.000000} s3={8:0.000000}] OUT[min={9:0.000000} max={10:0.000000} mean={11:0.000000} rms={12:0.000000}]",
                        dbgBlocks, dbgInMin, dbgInMax, dbgInMean, dbgInRms, dbgIn0, dbgIn1, dbgIn2, dbgIn3,
                        dbgOutMin, dbgOutMax, dbgOutMean, dbgOutRms));
#if HAVE_ASIO
                    Log("asio detect: " + AsioEngine.DetectInfo);
                    Log("asio channels: " + AsioEngine.ChannelInfoText);
#endif
                    Log(string.Format(
                        "  channels={0} CH1[min={1:0.000000} max={2:0.000000} mean={3:0.000000} rms={4:0.000000}] CH2[rms={5:0.000000} pk={6:0.000000}] CH3[rms={7:0.000000} pk={8:0.000000}] CH4[rms={9:0.000000} pk={10:0.000000}]",
                        dbgChannels, dbgIn2ChMin, dbgIn2ChMax, dbgIn2ChMean, dbgIn2ChRms,
                        dbgCh3Rms, dbgCh3Peak, dbgCh4Rms, dbgCh4Peak, 0f, 0f));
                }
            }

            if (pluginPanel.Width != container.ClientSize.Width || pluginPanel.Height != container.ClientSize.Height)
                CenterPluginPanel();
        }

        private static double ToDb(float v)
        {
            if (v <= 1e-5f) return -100.0;
            return 20.0 * Math.Log10(v);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            uiTimer.Stop();
            dspReady = false;
            StopAudio();
            try { if (host != null) host.Dispose(); } catch { }
            host = null;
            base.OnFormClosing(e);
        }
    }
}
