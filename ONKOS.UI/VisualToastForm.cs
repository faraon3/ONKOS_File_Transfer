using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Windows.Forms;
using ONKOS.Core.Notifications;
using ONKOS.Core.Storage;

namespace ONKOS.UI
{
    public sealed class VisualToastForm : Form
    {
        private static readonly List<VisualToastForm> ActiveToasts = new List<VisualToastForm>();

        private readonly Timer _closeTimer;
        private readonly Timer _animTimer;
        private readonly int _targetX;
        private int _targetY;
        private readonly NotificationRecord _record;
        private readonly ThemePalette _palette;

        public VisualToastForm(NotificationRecord record, int durationSeconds, Action onOpenAction = null)
        {
            _record = record ?? new NotificationRecord();
            _palette = ThemeManager.GetCurrentPalette();

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(364, 76);
            BackColor = _palette.SurfaceBg;
            ForeColor = _palette.TextPrimary;
            Font = ThemeManager.BodyFont;
            Opacity = ThemeManager.AreAnimationsEnabled() ? 0.0 : 0.98;

            Screen screen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            Rectangle work = screen.WorkingArea;
            _targetX = Math.Max(work.Left + 12, work.Right - Width - 18);

            int stackIndex = ActiveToasts.Count;
            _targetY = Math.Max(work.Top + 12, work.Bottom - Height - 18 - (stackIndex * (Height + 10)));
            Location = new Point(_targetX, ThemeManager.AreAnimationsEnabled() ? _targetY + 16 : _targetY);

            var lblTitle = new Label
            {
                Text = _record.Title ?? "Notificación",
                Font = ThemeManager.BodyFont,
                ForeColor = _palette.TextPrimary,
                Location = new Point(52, 14),
                Size = new Size(216, 20)
            };

            string detailText = !string.IsNullOrWhiteSpace(_record.SenderOrTarget)
                ? _record.SenderOrTarget
                : (_record.Detail ?? string.Empty);

            var lblSub = new Label
            {
                Text = detailText,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Location = new Point(52, 37),
                Size = new Size(216, 22)
            };

            var btnOpen = new Button
            {
                Text = "Abrir",
                Size = new Size(64, 30),
                Location = new Point(276, 23),
                TabStop = true
            };
            ThemeManager.ConfigureSmoothButton(btnOpen, _palette, ButtonVariant.Primary, 12);
            btnOpen.Click += (s, e) =>
            {
                Close();
                onOpenAction?.Invoke();
            };

            var btnDismiss = new Button
            {
                Text = string.Empty,
                Size = new Size(20, 20),
                Location = new Point(Width - 26, 6),
                TabStop = true
            };
            ThemeManager.ConfigureSmoothButton(btnDismiss, _palette, ButtonVariant.Secondary, 10);
            btnDismiss.Paint += (s, e) =>
                LineIcons.DrawIcon(e.Graphics, LineIconKind.Close, new Rectangle(4, 4, 12, 12), _palette.TextSecondary, 1.5F);
            btnDismiss.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { lblTitle, lblSub, btnOpen, btnDismiss });

            _animTimer = new Timer { Interval = 16 };
            _animTimer.Tick += (s, e) =>
            {
                if (IsDisposed || Disposing) return;
                if (!ThemeManager.AreAnimationsEnabled())
                {
                    Location = new Point(_targetX, _targetY);
                    Opacity = 0.98;
                    _animTimer.Stop();
                    return;
                }

                if (Location.Y > _targetY)
                    Location = new Point(_targetX, Math.Max(_targetY, Location.Y - 3));
                if (Opacity < 0.98)
                    Opacity = Math.Min(0.98, Opacity + 0.16);
                if (Location.Y <= _targetY && Opacity >= 0.98)
                    _animTimer.Stop();
            };

            int ms = Math.Max(3, Math.Min(20, durationSeconds)) * 1000;
            _closeTimer = new Timer { Interval = ms };
            _closeTimer.Tick += (s, e) =>
            {
                _closeTimer.Stop();
                Close();
            };

            Shown += (s, e) =>
            {
                ActiveToasts.Add(this);
                PlayNotificationSound(_record.Category);
                _animTimer.Start();
                _closeTimer.Start();
            };

            FormClosed += (s, e) =>
            {
                ActiveToasts.Remove(this);
                RepositionRemainingToasts();
                _animTimer.Stop();
                _animTimer.Dispose();
                _closeTimer.Stop();
                _closeTimer.Dispose();
            };
        }

        public static bool IsSoundEnabled()
        {
            try
            {
                string flagFile = Path.Combine(PathAndAclHelper.BaseDataFolder, "sonido_notificaciones.txt");
                if (!File.Exists(flagFile))
                    return false;
                string raw = File.ReadAllText(flagFile).Trim();
                return string.Equals(raw, "1", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void SetSoundEnabled(bool enabled)
        {
            try
            {
                PathAndAclHelper.EnsureSecureDirectories();
                string flagFile = Path.Combine(PathAndAclHelper.BaseDataFolder, "sonido_notificaciones.txt");
                File.WriteAllText(flagFile, enabled ? "1" : "0");
            }
            catch (Exception)
            {
            }
        }

        private static void PlayNotificationSound(NotificationCategory category)
        {
            if (!IsSoundEnabled())
                return;

            try
            {
                switch (category)
                {
                    case NotificationCategory.Error:
                        SystemSounds.Hand.Play();
                        break;
                    case NotificationCategory.AuthorizationRequest:
                        SystemSounds.Exclamation.Play();
                        break;
                    default:
                        SystemSounds.Asterisk.Play();
                        break;
                }
            }
            catch (Exception)
            {
            }
        }

        private static void RepositionRemainingToasts()
        {
            Screen screen = Screen.PrimaryScreen;
            if (screen == null) return;
            Rectangle work = screen.WorkingArea;

            for (int i = 0; i < ActiveToasts.Count; i++)
            {
                VisualToastForm t = ActiveToasts[i];
                if (t == null || t.IsDisposed) continue;
                t._targetY = Math.Max(work.Top + 12, work.Bottom - t.Height - 18 - (i * (t.Height + 10)));
                t.Location = new Point(t._targetX, t._targetY);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            var r = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 15F))
            using (var b = new SolidBrush(_palette.SurfaceBg))
            using (var pen = new Pen(_palette.BorderSoft, 1.2F))
            {
                e.Graphics.FillPath(b, gp);
                e.Graphics.DrawPath(pen, gp);
            }

            Color accent;
            LineIconKind kind;
            switch (_record.Category)
            {
                case NotificationCategory.Error:
                    accent = _palette.StatusError;
                    kind = LineIconKind.ErrorCircle;
                    break;
                case NotificationCategory.Received:
                case NotificationCategory.Sent:
                    accent = _palette.StatusSuccess;
                    kind = LineIconKind.CheckCircle;
                    break;
                case NotificationCategory.AuthorizationRequest:
                    accent = _palette.StatusWarning;
                    kind = LineIconKind.Lock;
                    break;
                default:
                    accent = _palette.AccentStart;
                    kind = LineIconKind.Bell;
                    break;
            }

            var pill = new RectangleF(6, 14, 4, Height - 28);
            using (GraphicsPath pPill = ThemeManager.CreateRoundedRectangle(pill, 2F))
            using (var pBrush = new SolidBrush(accent))
            {
                e.Graphics.FillPath(pBrush, pPill);
            }

            var badge = new RectangleF(16, 22, 30, 30);
            using (GraphicsPath bPath = ThemeManager.CreateRoundedRectangle(badge, 9F))
            using (var bBrush = new SolidBrush(Color.FromArgb(26, accent)))
            {
                e.Graphics.FillPath(bBrush, bPath);
            }

            LineIcons.DrawIcon(e.Graphics, kind, new Rectangle(21, 27, 20, 20), accent, 1.75F);
        }

        protected override bool ShowWithoutActivation => true;
    }
}
