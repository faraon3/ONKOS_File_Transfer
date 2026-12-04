using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ONKOS.UI
{
    public sealed class ModernScrollContainer : Panel
    {
        private readonly Panel _viewport;
        private readonly Panel _content;
        private readonly VScrollBarTrack _track;

        public Panel ContentPanel => _content;

        public ModernScrollContainer()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;

            _viewport = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = false
            };

            _content = new Panel
            {
                Location = new Point(0, 0),
                Width = 200,
                Height = 10,
                AutoSize = false
            };

            _track = new VScrollBarTrack
            {
                Dock = DockStyle.Right,
                Width = 14,
                Visible = false
            };

            _track.ScrollChanged += (s, offset) =>
            {
                _content.Top = -offset;
            };

            _viewport.Controls.Add(_content);
            Controls.Add(_viewport);
            Controls.Add(_track);

            _viewport.Resize += (s, e) => SyncLayout();
            _content.Resize += (s, e) => SyncLayout();
            _viewport.MouseWheel += OnWheel;
            _content.MouseWheel += OnWheel;
        }

        public void AttachWheelRecursive(Control root)
        {
            if (root == null) return;
            root.MouseWheel += OnWheel;
            foreach (Control child in root.Controls)
                AttachWheelRecursive(child);
        }

        public void SyncLayout()
        {
            if (IsDisposed || Disposing) return;

            int viewH = Math.Max(1, _viewport.ClientSize.Height);
            int contentH = Math.Max(0, _content.Height);
            bool needScroll = contentH > viewH;

            _track.Visible = needScroll;
            int targetW = Math.Max(40, _viewport.ClientSize.Width);
            if (_content.Width != targetW)
                _content.Width = targetW;

            if (!needScroll)
            {
                _content.Top = 0;
                _track.UpdateMetrics(viewH, contentH, 0);
            }
            else
            {
                int maxScroll = Math.Max(0, contentH - viewH);
                int currentOffset = Math.Max(0, Math.Min(maxScroll, -_content.Top));
                _content.Top = -currentOffset;
                _track.UpdateMetrics(viewH, contentH, currentOffset);
            }
        }

        private void OnWheel(object sender, MouseEventArgs e)
        {
            if (!_track.Visible) return;
            int step = Math.Max(24, Math.Abs(e.Delta) / 3);
            int delta = e.Delta > 0 ? -step : step;
            _track.ScrollBy(delta);
        }

        private sealed class VScrollBarTrack : Control
        {
            private int _viewHeight;
            private int _contentHeight;
            private int _scrollOffset;
            private bool _dragging;
            private int _dragStartY;
            private int _dragStartOffset;
            private bool _hovered;

            public event EventHandler<int> ScrollChanged;

            public VScrollBarTrack()
            {
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw,
                    true);
                Cursor = Cursors.Hand;
            }

            public void UpdateMetrics(int viewHeight, int contentHeight, int offset)
            {
                _viewHeight = Math.Max(1, viewHeight);
                _contentHeight = Math.Max(1, contentHeight);
                _scrollOffset = Math.Max(0, offset);
                Invalidate();
            }

            public void ScrollBy(int delta)
            {
                int maxOffset = Math.Max(0, _contentHeight - _viewHeight);
                int next = Math.Max(0, Math.Min(maxOffset, _scrollOffset + delta));
                if (next != _scrollOffset)
                {
                    _scrollOffset = next;
                    Invalidate();
                    ScrollChanged?.Invoke(this, _scrollOffset);
                }
            }

            private RectangleF GetThumbRect()
            {
                int trackH = Math.Max(10, Height - 6);
                float ratio = Math.Min(1F, (float)_viewHeight / _contentHeight);
                float thumbH = Math.Max(26F, trackH * ratio);
                int maxOffset = Math.Max(1, _contentHeight - _viewHeight);
                float scrollRatio = Math.Min(1F, (float)_scrollOffset / maxOffset);
                float y = 3F + (trackH - thumbH) * scrollRatio;
                float w = _hovered || _dragging ? 8F : 6F;
                float x = (Width - w) / 2F;
                return new RectangleF(x, y, w, thumbH);
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                _hovered = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hovered = false;
                Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;

                RectangleF thumb = GetThumbRect();
                if (thumb.Contains(e.Location))
                {
                    _dragging = true;
                    _dragStartY = e.Y;
                    _dragStartOffset = _scrollOffset;
                    Invalidate();
                }
                else
                {
                    int step = (int)(_viewHeight * 0.75F);
                    ScrollBy(e.Y < thumb.Top ? -step : step);
                }
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (!_dragging) return;

                RectangleF thumb = GetThumbRect();
                float usableTrack = Math.Max(1F, (Height - 6) - thumb.Height);
                int maxOffset = Math.Max(1, _contentHeight - _viewHeight);
                int dy = e.Y - _dragStartY;
                int next = _dragStartOffset + (int)Math.Round((dy / usableTrack) * maxOffset);
                next = Math.Max(0, Math.Min(maxOffset, next));

                if (next != _scrollOffset)
                {
                    _scrollOffset = next;
                    Invalidate();
                    ScrollChanged?.Invoke(this, _scrollOffset);
                }
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (_dragging)
                {
                    _dragging = false;
                    Invalidate();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                ThemePalette p = ThemeManager.GetCurrentPalette();
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

                Color bg = Parent != null ? Parent.BackColor : p.WindowBg;
                using (var clear = new SolidBrush(bg))
                    e.Graphics.FillRectangle(clear, ClientRectangle);

                if (_contentHeight <= _viewHeight)
                    return;

                using (var rail = new SolidBrush(Color.FromArgb(18, p.TextSecondary)))
                {
                    RectangleF railRect = new RectangleF((Width - 2F) / 2F, 5F, 2F, Math.Max(1, Height - 10));
                    using (GraphicsPath railPath = ThemeManager.CreateRoundedRectangle(railRect, 1F))
                        e.Graphics.FillPath(rail, railPath);
                }

                RectangleF thumb = GetThumbRect();
                Color thumbColor = (_hovered || _dragging)
                    ? p.AccentStart
                    : Color.FromArgb(190, p.TextSecondary);

                using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(thumb, thumb.Width / 2F))
                using (var brush = new SolidBrush(thumbColor))
                {
                    e.Graphics.FillPath(brush, gp);
                }
            }
        }
    }
}
