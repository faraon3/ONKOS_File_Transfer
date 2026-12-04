using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;
using ONKOS.Core.Discovery;
using ONKOS.Core.Logging;
using ONKOS.Core.Security;
using ONKOS.Core.Storage;

namespace ONKOS.UI
{
    public sealed class SettingsForm : Form
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "ONKOSFileTransfer";

        private readonly TextBox _txtInbox;
        private readonly ComboBox _cmbTheme;
        private readonly ToggleSwitchControl _swAutoStart;
        private readonly ToggleSwitchControl _swAutoAccept;
        private readonly ToggleSwitchControl _swSound;
        private readonly Panel _pnlAdvanced;
        private readonly TextBox _txtDiag;
        private readonly Timer _fadeTimer;
        private bool _advExpanded;

        public SettingsForm()
        {
            ThemePalette p = ThemeManager.GetCurrentPalette();

            Text = "Configuración";
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Size = new Size(480, 620);
            MinimumSize = new Size(420, 480);
            StartPosition = FormStartPosition.CenterParent;
            Opacity = ThemeManager.AreAnimationsEnabled() ? 0.0 : 1.0;
            BackColor = p.WindowBg;
            ForeColor = p.TextPrimary;
            Font = ThemeManager.BodyFont;

            var scrollSettings = new ModernScrollContainer
            {
                Dock = DockStyle.Fill,
                BackColor = p.WindowBg
            };
            var root = scrollSettings.ContentPanel;
            root.Padding = new Padding(18);
            root.Height = 580;
            root.BackColor = p.WindowBg;
            scrollSettings.Resize += (s, e) =>
            {
                root.Height = Math.Max(580, scrollSettings.ClientSize.Height);
                scrollSettings.SyncLayout();
            };

            var lblTitle = new Label
            {
                Text = "Configuración",
                Font = ThemeManager.SectionFont,
                ForeColor = p.TextPrimary,
                Location = new Point(18, 14),
                AutoSize = true
            };

            var lblInbox = new Label
            {
                Text = "Carpeta de recibidos",
                Font = ThemeManager.SecondaryFont,
                ForeColor = p.TextSecondary,
                Location = new Point(18, 52),
                AutoSize = true
            };
            _txtInbox = new TextBox
            {
                Text = AppSettingsStore.GetInboxFolder(),
                Location = new Point(18, 74),
                Size = new Size(320, 28),
                BackColor = p.SurfaceBg,
                ForeColor = p.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                TabStop = true
            };
            _txtInbox.Leave += (s, e) => SaveInboxSafe();

            var btnPick = new Button { Text = "Elegir", Size = new Size(88, 28), Location = new Point(346, 74), TabStop = true };
            ThemeManager.ConfigureSmoothButton(btnPick, p, ButtonVariant.Secondary, 10);
            btnPick.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.SelectedPath = Directory.Exists(_txtInbox.Text) ? _txtInbox.Text : AppSettingsStore.GetInboxFolder();
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    {
                        _txtInbox.Text = dlg.SelectedPath;
                        SaveInboxSafe();
                    }
                }
            };

            var lblTheme = new Label
            {
                Text = "Apariencia",
                Font = ThemeManager.SecondaryFont,
                ForeColor = p.TextSecondary,
                Location = new Point(18, 116),
                AutoSize = true
            };
            _cmbTheme = new ComboBox
            {
                Location = new Point(18, 138),
                Width = 170,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = p.SurfaceBg,
                ForeColor = p.TextPrimary,
                TabStop = true
            };
            _cmbTheme.Items.AddRange(new object[] { "Claro", "Oscuro", "Automático" });
            _cmbTheme.SelectedIndex = p.RequestedMode == AppThemeMode.Dark ? 1 : (p.RequestedMode == AppThemeMode.Auto ? 2 : 0);
            _cmbTheme.SelectedIndexChanged += (s, e) =>
            {
                AppThemeMode mode = _cmbTheme.SelectedIndex == 1
                    ? AppThemeMode.Dark
                    : (_cmbTheme.SelectedIndex == 2 ? AppThemeMode.Auto : AppThemeMode.Light);
                ThemeManager.SaveMode(mode);
            };

            _swAutoStart = new ToggleSwitchControl("Iniciar con Windows", p)
            {
                Size = new Size(416, 36),
                Location = new Point(18, 182),
                Checked = IsAutoStartEnabled()
            };
            _swAutoStart.CheckedChanged += (s, e) => SetAutoStartEnabled(_swAutoStart.Checked);

            ReceiverPolicy pol = ReceiverPolicyStore.Load();
            _swAutoAccept = new ToggleSwitchControl("Autoaceptar equipos autorizados", p)
            {
                Size = new Size(416, 36),
                Location = new Point(18, 224),
                Checked = pol.AutoAcceptAuthorized
            };
            _swAutoAccept.CheckedChanged += (s, e) =>
            {
                try
                {
                    ReceiverPolicy cur = ReceiverPolicyStore.Load();
                    cur.AutoAcceptAuthorized = _swAutoAccept.Checked;
                    ReceiverPolicyStore.Save(cur);
                }
                catch (Exception ex)
                {
                    ModernAlertDialog.ShowError(this, "No se pudo guardar la política", ex.Message);
                }
            };

            _swSound = new ToggleSwitchControl("Sonido en notificaciones (desactivado por defecto)", p)
            {
                Size = new Size(416, 36),
                Location = new Point(18, 266),
                Checked = VisualToastForm.IsSoundEnabled()
            };
            _swSound.CheckedChanged += (s, e) => VisualToastForm.SetSoundEnabled(_swSound.Checked);

            var lnkAdv = new LinkLabel
            {
                Text = "Avanzado y diagnóstico",
                Font = ThemeManager.SecondaryFont,
                LinkColor = p.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Location = new Point(18, 316),
                AutoSize = true
            };
            lnkAdv.Click += (s, e) =>
            {
                _advExpanded = !_advExpanded;
                _pnlAdvanced.Visible = _advExpanded;
                if (_advExpanded)
                    _txtDiag.Text = BuildDiagnostic();
            };

            _pnlAdvanced = new Panel
            {
                Location = new Point(18, 342),
                Size = new Size(416, 200),
                Visible = false
            };

            var btnRefreshDiag = new Button { Text = "Actualizar diagnóstico", Size = new Size(146, 28), Location = new Point(0, 0), TabStop = true };
            ThemeManager.ConfigureSmoothButton(btnRefreshDiag, p, ButtonVariant.Secondary, 8);
            btnRefreshDiag.Click += (s, e) => _txtDiag.Text = BuildDiagnostic();

            var btnCopy = new Button { Text = "Copiar informe", Size = new Size(118, 28), Location = new Point(152, 0), TabStop = true };
            ThemeManager.ConfigureSmoothButton(btnCopy, p, ButtonVariant.Secondary, 8);
            btnCopy.Click += (s, e) =>
            {
                if (!string.IsNullOrWhiteSpace(_txtDiag.Text))
                    Clipboard.SetText(_txtDiag.Text);
            };

            var btnLogs = new Button { Text = "Ver logs", Size = new Size(88, 28), Location = new Point(276, 0), TabStop = true };
            ThemeManager.ConfigureSmoothButton(btnLogs, p, ButtonVariant.Secondary, 8);
            btnLogs.Click += (s, e) =>
            {
                PathAndAclHelper.EnsureSecureDirectories();
                Process.Start("explorer.exe", FileLogger.Instance.LogsFolder);
            };

            _txtDiag = new TextBox
            {
                Location = new Point(0, 34),
                Size = new Size(416, 160),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                BackColor = p.SurfaceBg,
                ForeColor = p.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };

            _pnlAdvanced.Controls.AddRange(new Control[] { btnRefreshDiag, btnCopy, btnLogs, _txtDiag });
            root.Controls.AddRange(new Control[] { lblTitle, lblInbox, _txtInbox, btnPick, lblTheme, _cmbTheme, _swAutoStart, _swAutoAccept, _swSound, lnkAdv, _pnlAdvanced });

            _fadeTimer = new Timer { Interval = 18 };
            _fadeTimer.Tick += (s, e) =>
            {
                if (!ThemeManager.AreAnimationsEnabled() || Opacity >= 1.0)
                {
                    Opacity = 1.0;
                    _fadeTimer.Stop();
                    return;
                }
                Opacity = Math.Min(1.0, Opacity + 0.16);
            };

            Controls.Add(scrollSettings);
            Load += (s, e) => _fadeTimer.Start();
            FormClosed += (s, e) =>
            {
                _fadeTimer.Stop();
                _fadeTimer.Dispose();
                DialogResult = DialogResult.OK;
            };
        }

        private void SaveInboxSafe()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_txtInbox.Text))
                    AppSettingsStore.SetInboxFolder(_txtInbox.Text.Trim());
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("UI.Settings", $"Error guardando carpeta ({ex.Message}).");
                ModernAlertDialog.ShowError(this, "Carpeta no válida", ex.Message);
            }
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false))
                {
                    object val = rk?.GetValue(RunValueName);
                    return val != null && !string.IsNullOrWhiteSpace(val.ToString());
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SetAutoStartEnabled(bool enable)
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
                {
                    if (rk == null) return;
                    if (enable)
                        rk.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                    else
                        rk.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("UI.Settings", $"Error actualizando inicio automático ({ex.Message}).");
            }
        }

        private static string BuildDiagnostic()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Equipo: " + Environment.MachineName + " · SO: " + Environment.OSVersion);
            try
            {
                using (var sc = new ServiceController("ONKOSTransferService"))
                    sb.AppendLine("Servicio: " + sc.Status + " · TCP 5050");
            }
            catch (Exception)
            {
                sb.AppendLine("Servicio: no disponible · TCP 5050");
            }

            foreach (SubnetInfo s in LanDiscoveryService.DetectActiveLanSubnets())
                sb.AppendLine($"Red: {s.LocalIp} / {s.SubnetMask} -> Broadcast {s.BroadcastAddress}");

            try
            {
                sb.AppendLine("Huella SHA-256: " + DeviceIdentityStore.GetOrCreateThumbprintSha256());
            }
            catch (Exception)
            {
            }

            string inbox = AppSettingsStore.GetInboxFolder();
            sb.AppendLine("Carpeta recibidos: " + inbox);
            string spaceReason;
            sb.AppendLine("Espacio libre suficiente: " + PathAndAclHelper.HasEnoughFreeSpace(inbox, 0L, out spaceReason));
            sb.AppendLine("Logs: " + FileLogger.Instance.LogsFolder);
            return sb.ToString();
        }

        private sealed class ToggleSwitchControl : Control
        {
            private readonly ThemePalette _palette;
            private bool _checked;

            public event EventHandler CheckedChanged;

            public bool Checked
            {
                get => _checked;
                set
                {
                    if (_checked == value) return;
                    _checked = value;
                    Invalidate();
                    CheckedChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            public ToggleSwitchControl(string label, ThemePalette palette)
            {
                Text = label;
                _palette = palette;
                TabStop = true;
                Cursor = Cursors.Hand;
                Font = ThemeManager.BodyFont;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
            }

            protected override void OnClick(EventArgs e)
            {
                base.OnClick(e);
                Focus();
                Checked = !_checked;
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    Checked = !_checked;
                }
                base.OnKeyDown(e);
            }

            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentBg = Parent != null ? Parent.BackColor : _palette.WindowBg;
                using (var bg = new SolidBrush(parentBg))
                    e.Graphics.FillRectangle(bg, ClientRectangle);

                var boxRect = new RectangleF(0.5F, 1F, Width - 1F, Height - 2F);
                using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(boxRect, 10F))
                using (var surf = new SolidBrush(_palette.SurfaceBg))
                using (var pen = new Pen(Focused ? _palette.AccentStart : _palette.BorderSoft, Focused ? 1.5F : 1F))
                {
                    e.Graphics.FillPath(surf, gp);
                    e.Graphics.DrawPath(pen, gp);
                }

                int trackW = 42;
                int trackH = 22;
                int trackX = Width - trackW - 12;
                int trackY = (Height - trackH) / 2;
                var trackRect = new RectangleF(trackX, trackY, trackW, trackH);

                using (GraphicsPath tPath = ThemeManager.CreateRoundedRectangle(trackRect, 11F))
                using (var tBrush = new SolidBrush(_checked ? _palette.AccentStart : _palette.ElevatedSurfaceBg))
                {
                    e.Graphics.FillPath(tBrush, tPath);
                }

                float knobSize = 16F;
                float knobX = _checked ? (trackX + trackW - knobSize - 3F) : (trackX + 3F);
                float knobY = trackY + 3F;
                using (var knobBrush = new SolidBrush(_checked ? Color.White : _palette.TextSecondary))
                {
                    e.Graphics.FillEllipse(knobBrush, knobX, knobY, knobSize, knobSize);
                }

                TextRenderer.DrawText(
                    e.Graphics,
                    Text,
                    Font,
                    new Rectangle(12, 0, Math.Max(60, Width - trackW - 28), Height),
                    _palette.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
    }
}
