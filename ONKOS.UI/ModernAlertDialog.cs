using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ONKOS.UI
{
    public enum ModernAlertKind
    {
        Info,
        Success,
        Warning,
        Error,
        Confirm
    }

    public sealed class ModernAlertDialog : Form
    {
        private readonly ThemePalette _palette;
        private readonly ModernAlertKind _kind;
        private readonly Timer _fadeTimer;

        private ModernAlertDialog(
            string title,
            string message,
            ModernAlertKind kind,
            string primaryButtonText,
            string secondaryButtonText)
        {
            _palette = ThemeManager.GetCurrentPalette();
            _kind = kind;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = _palette.SurfaceBg;
            ForeColor = _palette.TextPrimary;
            Font = ThemeManager.BodyFont;
            Opacity = ThemeManager.AreAnimationsEnabled() ? 0.0 : 1.0;

            int width = 410;
            Size textBounds = TextRenderer.MeasureText(
                message ?? string.Empty,
                ThemeManager.BodyFont,
                new Size(width - 84, 420),
                TextFormatFlags.WordBreak);

            int bodyHeight = Math.Max(44, textBounds.Height + 8);
            int totalHeight = 76 + bodyHeight + 58;
            Size = new Size(width, Math.Min(480, totalHeight));

            var lblTitle = new Label
            {
                Text = string.IsNullOrWhiteSpace(title) ? UiResources.AppTitle : title,
                Font = ThemeManager.SectionFont,
                ForeColor = _palette.TextPrimary,
                Location = new Point(62, 22),
                Size = new Size(width - 96, 26)
            };

            var btnClose = new Button
            {
                Text = "×",
                Size = new Size(28, 28),
                Location = new Point(width - 38, 16)
            };
            ThemeManager.ConfigureSmoothButton(btnClose, _palette, ButtonVariant.Secondary, 14);
            btnClose.Click += (s, e) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            var lblMsg = new Label
            {
                Text = message ?? string.Empty,
                Font = ThemeManager.BodyFont,
                ForeColor = _palette.TextSecondary,
                Location = new Point(62, 54),
                Size = new Size(width - 84, bodyHeight)
            };

            int btnY = Height - 50;
            var btnPrimary = new Button
            {
                Text = string.IsNullOrWhiteSpace(primaryButtonText) ? "Aceptar" : primaryButtonText,
                Size = new Size(106, 34),
                Location = new Point(width - 124, btnY)
            };
            ButtonVariant primaryVariant = (kind == ModernAlertKind.Error || kind == ModernAlertKind.Confirm)
                ? ButtonVariant.Primary
                : ButtonVariant.Primary;
            ThemeManager.ConfigureSmoothButton(btnPrimary, _palette, primaryVariant, 12);
            btnPrimary.Click += (s, e) =>
            {
                DialogResult = DialogResult.OK;
                Close();
            };

            Controls.AddRange(new Control[] { lblTitle, btnClose, lblMsg, btnPrimary });
            AcceptButton = btnPrimary;

            if (!string.IsNullOrWhiteSpace(secondaryButtonText))
            {
                var btnSecondary = new Button
                {
                    Text = secondaryButtonText,
                    Size = new Size(100, 34),
                    Location = new Point(width - 232, btnY)
                };
                ThemeManager.ConfigureSmoothButton(btnSecondary, _palette, ButtonVariant.Secondary, 12);
                btnSecondary.Click += (s, e) =>
                {
                    DialogResult = DialogResult.Cancel;
                    Close();
                };
                Controls.Add(btnSecondary);
                CancelButton = btnSecondary;
            }
            else
            {
                CancelButton = btnPrimary;
            }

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

            Load += (s, e) => _fadeTimer.Start();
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

            var cardRect = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(cardRect, 16F))
            using (var bg = new SolidBrush(_palette.SurfaceBg))
            using (var border = new Pen(_palette.BorderSoft, 1.2F))
            {
                e.Graphics.FillPath(bg, gp);
                e.Graphics.DrawPath(border, gp);
            }

            Color badgeBg;
            Color iconColor;
            LineIconKind iconKind;

            switch (_kind)
            {
                case ModernAlertKind.Success:
                    iconColor = _palette.StatusSuccess;
                    badgeBg = Color.FromArgb(26, _palette.StatusSuccess);
                    iconKind = LineIconKind.CheckCircle;
                    break;
                case ModernAlertKind.Warning:
                case ModernAlertKind.Confirm:
                    iconColor = _palette.StatusWarning;
                    badgeBg = Color.FromArgb(28, _palette.StatusWarning);
                    iconKind = LineIconKind.PauseIcon;
                    break;
                case ModernAlertKind.Error:
                    iconColor = _palette.StatusError;
                    badgeBg = Color.FromArgb(26, _palette.StatusError);
                    iconKind = LineIconKind.ErrorCircle;
                    break;
                default:
                    iconColor = _palette.AccentStart;
                    badgeBg = Color.FromArgb(24, _palette.AccentStart);
                    iconKind = LineIconKind.Bell;
                    break;
            }

            var badgeRect = new RectangleF(18, 20, 34, 34);
            using (GraphicsPath bPath = ThemeManager.CreateRoundedRectangle(badgeRect, 11F))
            using (var bBrush = new SolidBrush(badgeBg))
            {
                e.Graphics.FillPath(bBrush, bPath);
            }

            LineIcons.DrawIcon(e.Graphics, iconKind, new Rectangle(24, 26, 22, 22), iconColor, 1.8F);
        }

        /// <summary>
        /// Crea el diálogo de confirmación para que el formulario propietario
        /// pueda mostrarlo con su propia superposición visual.
        /// </summary>
        public static Form CreateConfirm(
            string title,
            string message,
            string confirmText = "Confirmar",
            string cancelText = "Cancelar")
        {
            return new ModernAlertDialog(
                title,
                message,
                ModernAlertKind.Confirm,
                confirmText,
                cancelText);
        }

        public static void ShowInfo(IWin32Window owner, string title, string message)
        {
            using (var dlg = new ModernAlertDialog(title, message, ModernAlertKind.Info, "Entendido", null))
                dlg.ShowDialog(owner);
        }

        public static void ShowSuccess(IWin32Window owner, string title, string message)
        {
            using (var dlg = new ModernAlertDialog(title, message, ModernAlertKind.Success, "Aceptar", null))
                dlg.ShowDialog(owner);
        }

        public static void ShowWarning(IWin32Window owner, string title, string message)
        {
            using (var dlg = new ModernAlertDialog(title, message, ModernAlertKind.Warning, "Aceptar", null))
                dlg.ShowDialog(owner);
        }

        public static void ShowError(IWin32Window owner, string title, string message)
        {
            using (var dlg = new ModernAlertDialog(title, message, ModernAlertKind.Error, "Cerrar", null))
                dlg.ShowDialog(owner);
        }

        public static bool ShowConfirm(IWin32Window owner, string title, string message, string confirmText = "Confirmar", string cancelText = "Cancelar")
        {
            using (var dlg = new ModernAlertDialog(title, message, ModernAlertKind.Confirm, confirmText, cancelText))
                return dlg.ShowDialog(owner) == DialogResult.OK;
        }
    }
}
