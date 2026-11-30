using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;
using ONKOS.Core.Models;
using ONKOS.Core.Storage;

namespace ONKOS.UI
{
    public sealed class ManualPeerDialog : Form
    {
        private readonly ThemePalette _palette;
        private readonly TextBox _txtName;
        private readonly TextBox _txtIp;
        private readonly Label _lblError;
        private readonly Timer _fadeTimer;

        public PeerInfo CreatedPeer { get; private set; }
        public bool SaveToAddressBook => true;

        public ManualPeerDialog()
        {
            _palette = ThemeManager.GetCurrentPalette();

            Text = "Agregar destinatario";
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Size = new Size(380, 260);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            Opacity = ThemeManager.AreAnimationsEnabled() ? 0.0 : 1.0;
            BackColor = _palette.SurfaceBg;
            ForeColor = _palette.TextPrimary;
            Font = ThemeManager.BodyFont;

            var lblHeader = new Label
            {
                Text = "Agregar persona o equipo",
                Font = ThemeManager.SectionFont,
                ForeColor = _palette.TextPrimary,
                Location = new Point(22, 18),
                AutoSize = true
            };

            var lblName = new Label
            {
                Text = "Nombre de la persona (como está registrada)",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Location = new Point(22, 54),
                AutoSize = true
            };

            _txtName = new TextBox
            {
                Location = new Point(22, 76),
                Size = new Size(336, 28),
                BackColor = _palette.WindowBg,
                ForeColor = _palette.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };

            var lblIp = new Label
            {
                Text = "Dirección IPv4 del equipo",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Location = new Point(22, 114),
                AutoSize = true
            };

            _txtIp = new TextBox
            {
                Location = new Point(22, 136),
                Size = new Size(336, 28),
                BackColor = _palette.WindowBg,
                ForeColor = _palette.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };

            _lblError = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.StatusError,
                Location = new Point(22, 170),
                Size = new Size(336, 20)
            };

            var btnAdd = new Button { Text = "Agregar", Size = new Size(102, 34), Location = new Point(256, 202) };
            ThemeManager.ConfigureSmoothButton(btnAdd, _palette, ButtonVariant.Primary, 12);
            btnAdd.Click += BtnAdd_Click;

            var btnCancel = new Button { Text = "Cancelar", Size = new Size(92, 34), Location = new Point(156, 202) };
            ThemeManager.ConfigureSmoothButton(btnCancel, _palette, ButtonVariant.Secondary, 12);
            btnCancel.Click += (s, e) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            _fadeTimer = new Timer { Interval = 16 };
            _fadeTimer.Tick += (s, e) =>
            {
                if (!ThemeManager.AreAnimationsEnabled() || Opacity >= 1.0)
                {
                    Opacity = 1.0;
                    _fadeTimer.Stop();
                    return;
                }
                Opacity = Math.Min(1.0, Opacity + 0.18);
            };

            AcceptButton = btnAdd;
            CancelButton = btnCancel;
            Controls.AddRange(new Control[] { lblHeader, lblName, _txtName, lblIp, _txtIp, _lblError, btnCancel, btnAdd });
            Load += (s, e) =>
            {
                _txtName.Focus();
                _fadeTimer.Start();
            };
            FormClosed += (s, e) =>
            {
                _fadeTimer.Stop();
                _fadeTimer.Dispose();
            };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 16F))
            using (var bg = new SolidBrush(_palette.SurfaceBg))
            using (var border = new Pen(_palette.BorderSoft, 1.2F))
            {
                e.Graphics.FillPath(bg, gp);
                e.Graphics.DrawPath(border, gp);
            }
        }

        private void BtnAdd_Click(object sender, EventArgs e)
        {
            string rawIp = (_txtIp.Text ?? string.Empty).Trim();
            IPAddress ip;
            if (!IPAddress.TryParse(rawIp, out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                _lblError.Text = "Ingresa una dirección IPv4 válida (ej. 192.168.1.45).";
                _txtIp.Focus();
                return;
            }

            string cleanName = UserProfileStore.SanitizeField(_txtName.Text);
            if (string.IsNullOrWhiteSpace(cleanName))
                cleanName = "Equipo " + ip;

            string area = "General";
            try
            {
                PeerInfo local;
                if (UserProfileStore.TryLoad(out local) && !string.IsNullOrWhiteSpace(local.Area))
                    area = local.Area;
            }
            catch (Exception)
            {
            }

            CreatedPeer = new PeerInfo
            {
                FullName = cleanName,
                Area = area,
                IPv4 = ip.ToString(),
                MachineName = ip.ToString(),
                LastSeenUtc = DateTime.UtcNow
            };

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
