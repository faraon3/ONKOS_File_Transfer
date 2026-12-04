using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ONKOS.UI
{
    /// <summary>
    /// Buscador reutilizable con el mismo lenguaje visual de ONKOS.
    /// </summary>
    public sealed class ModernSearchBox : UserControl
    {
        private readonly ThemePalette _palette;
        private readonly TextBox _input;
        private readonly Label _placeholder;
        private bool _focused;

        public new event EventHandler TextChanged;

        public new string Text
        {
            get => _input.Text;
            set => _input.Text = value ?? string.Empty;
        }

        public string PlaceholderText
        {
            get => _placeholder.Text;
            set
            {
                _placeholder.Text = value ?? string.Empty;
                UpdatePlaceholder();
            }
        }

        public ModernSearchBox(ThemePalette palette)
        {
            _palette = palette ?? ThemeManager.GetCurrentPalette();
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);

            Height = 38;
            MinimumSize = new Size(120, 34);
            BackColor = _palette.WindowBg;
            Font = ThemeManager.BodyFont;
            Cursor = Cursors.IBeam;

            _input = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextPrimary,
                Font = ThemeManager.BodyFont,
                Location = new Point(36, 9),
                Size = new Size(220, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                TabStop = true
            };

            _placeholder = new Label
            {
                Text = "Buscar...",
                AutoSize = false,
                Location = new Point(36, 9),
                Size = new Size(220, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextSecondary,
                Font = ThemeManager.SecondaryFont,
                Cursor = Cursors.IBeam
            };
            _placeholder.Click += (s, e) => _input.Focus();

            _input.TextChanged += (s, e) =>
            {
                UpdatePlaceholder();
                TextChanged?.Invoke(this, EventArgs.Empty);
                Invalidate();
            };
            _input.GotFocus += (s, e) => { _focused = true; UpdatePlaceholder(); Invalidate(); };
            _input.LostFocus += (s, e) => { _focused = false; Invalidate(); };

            Controls.Add(_input);
            Controls.Add(_placeholder);
            Resize += (s, e) => LayoutInput();
            LayoutInput();
            UpdatePlaceholder();
        }

        private void LayoutInput()
        {
            int width = Math.Max(30, ClientSize.Width - 48);
            _input.Width = width;
            _placeholder.Width = width;
            _input.Top = Math.Max(6, (ClientSize.Height - _input.Height) / 2);
            _placeholder.Top = _input.Top + 1;
        }

        private void UpdatePlaceholder()
        {
            if (_placeholder != null && _input != null)
                _placeholder.Visible = string.IsNullOrEmpty(_input.Text) && !_input.Focused;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF bounds = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using (GraphicsPath path = ThemeManager.CreateRoundedRectangle(bounds, 10F))
            using (var fill = new SolidBrush(_palette.SurfaceBg))
            using (var border = new Pen(_focused ? _palette.AccentStart : _palette.BorderSoft, _focused ? 1.5F : 1F))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }
            LineIcons.DrawIcon(e.Graphics, LineIconKind.Search,
                new Rectangle(11, Math.Max(8, (Height - 18) / 2), 18, 18),
                _focused ? _palette.AccentStart : _palette.TextSecondary, 1.6F);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            _input.Focus();
        }
    }
}
