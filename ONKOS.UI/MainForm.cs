using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ONKOS.Core.Discovery;
using ONKOS.Core.Logging;
using ONKOS.Core.Models;
using ONKOS.Core.Notifications;
using ONKOS.Core.Security;
using ONKOS.Core.Storage;
using ONKOS.Core.Transfers;

namespace ONKOS.UI
{
    public sealed class MainForm : Form
    {
        private sealed class DoubleBufferedPanel : Panel
        {
            public DoubleBufferedPanel()
            {
                DoubleBuffered = true;
                ResizeRedraw = true;
            }
        }

        private sealed class QueueCardTag
        {
            public TransferJob Job { get; set; }
            public string Key { get; set; }
            public Button BtnPause { get; set; }
            public Button BtnCancel { get; set; }
            public Button BtnRetry { get; set; }
            public LinkLabel LnkTech { get; set; }
        }

        private sealed class ModernAvatarMenuRenderer : ToolStripProfessionalRenderer
        {
            private readonly ThemePalette _palette;

            public ModernAvatarMenuRenderer(ThemePalette palette)
                : base(new ModernAvatarColorTable(palette))
            {
                _palette = palette;
                RoundedEdges = false;
            }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.ToolStrip.BackColor = _palette.SurfaceBg;

                var rect = new RectangleF(0.5F, 0.5F, e.ToolStrip.Width - 1F, e.ToolStrip.Height - 1F);
                using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(rect, 10F))
                {
                    try
                    {
                        using (var regPath = ThemeManager.CreateRoundedRectangle(new RectangleF(0, 0, e.ToolStrip.Width, e.ToolStrip.Height), 10F))
                        {
                            e.ToolStrip.Region = new Region(regPath);
                        }
                    }
                    catch
                    {
                    }

                    using (var brush = new SolidBrush(_palette.SurfaceBg))
                    using (var pen = new Pen(_palette.BorderSoft, 1F))
                    {
                        e.Graphics.FillPath(brush, gp);
                        e.Graphics.DrawPath(pen, gp);
                    }
                }
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
            }

            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
            {
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var itemRect = new RectangleF(4F, 1.5F, e.Item.Width - 8F, e.Item.Height - 3F);

                if (e.Item.Selected && e.Item.Enabled)
                {
                    using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(itemRect, 7F))
                    using (var brush = new SolidBrush(_palette.HoverSurfaceBg))
                    using (var pen = new Pen(_palette.AccentStart, 1F))
                    {
                        e.Graphics.FillPath(brush, gp);
                        e.Graphics.DrawPath(pen, gp);
                    }
                }
                else
                {
                    using (var brush = new SolidBrush(_palette.SurfaceBg))
                    {
                        e.Graphics.FillRectangle(brush, 0, 0, e.Item.Width, e.Item.Height);
                    }
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                Color textColor = !e.Item.Enabled
                    ? _palette.TextSecondary
                    : _palette.TextPrimary;

                var textRect = new Rectangle(
                    14,
                    e.TextRectangle.Y,
                    Math.Max(40, e.Item.Width - 24),
                    e.TextRectangle.Height);

                TextRenderer.DrawText(
                    e.Graphics,
                    e.Text,
                    e.TextFont,
                    textRect,
                    textColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                using (var bgBrush = new SolidBrush(_palette.SurfaceBg))
                {
                    e.Graphics.FillRectangle(bgBrush, 0, 0, e.Item.Width, e.Item.Height);
                }
                int y = e.Item.Height / 2;
                using (var pen = new Pen(_palette.BorderSoft, 1F))
                {
                    e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
                }
            }

            private sealed class ModernAvatarColorTable : ProfessionalColorTable
            {
                private readonly ThemePalette _palette;

                public ModernAvatarColorTable(ThemePalette palette)
                {
                    _palette = palette;
                    UseSystemColors = false;
                }

                public override Color ToolStripDropDownBackground => _palette.SurfaceBg;
                public override Color MenuBorder => _palette.BorderSoft;
                public override Color MenuItemBorder => Color.Transparent;
                public override Color MenuItemSelected => _palette.HoverSurfaceBg;
                public override Color MenuItemSelectedGradientBegin => _palette.HoverSurfaceBg;
                public override Color MenuItemSelectedGradientEnd => _palette.HoverSurfaceBg;
                public override Color ImageMarginGradientBegin => _palette.SurfaceBg;
                public override Color ImageMarginGradientMiddle => _palette.SurfaceBg;
                public override Color ImageMarginGradientEnd => _palette.SurfaceBg;
            }
        }

        private readonly LanDiscoveryService _discovery = new LanDiscoveryService();
        private readonly TransferQueueManager _queue = new TransferQueueManager();
        private readonly CancellationTokenSource _uiCts = new CancellationTokenSource();
        private readonly System.Windows.Forms.Timer _liveSyncTimer;
        private readonly System.Windows.Forms.Timer _fadeTimer;
        private readonly NotifyIcon _trayIcon;
        private readonly ContextMenuStrip _trayMenu;
        private readonly ContextMenuStrip _avatarMenu;
        private readonly Action<IReadOnlyList<TransferJob>> _batchCompletedHandler;
        private readonly Dictionary<string, Bitmap> _shellIconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        private PeerInfo _localProfile;
        private ThemePalette _palette;
        private long _cachedSelectionBytes;
        private int _lastSeenUnseenCount = -1;
        private string _lastShownNotificationId;
        private bool _allowExit;
        private string _activeAreaFilter = "Todos";
        private bool _isSendingMode;
        private bool _isRecipientStep;
        private bool _isLoadingFiles;
        private bool _isResettingProgress;
        private bool _batchAlreadyReset;
        private int _actionProgressPct;
        private string _actionProgressEta = string.Empty;
        private string _actionProgressLabel = string.Empty;
        private bool _isDragHovering;
        private int _hoveredFileIndex = -1;
        private string _hoveredQueueKey = string.Empty;
        private string _lastQueueSignature = string.Empty;

        private List<PeerInfo> _cachedPeers = new List<PeerInfo>();
        private readonly List<string> _selectedPaths = new List<string>();
        private readonly HashSet<string> _selectedPeerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _expandedQueueErrors = new Dictionary<string, string>(StringComparer.Ordinal);

        // Cabecera
        private readonly Panel _pnlHeader;
        private readonly Panel _pnlBackBtn;
        private readonly Panel _pnlLogoBtn;
        private readonly Panel _pnlThemeBtn;
        private readonly Panel _pnlAvatarBtn;
        private readonly Panel _pnlBellBtn;
        private readonly Label _lblUserName;
        private readonly Label _lblUserArea;
        private bool _hasUnreadNotifications;

        // Estado 1: Vacío
        private readonly Panel _pnlEmptyState;
        private readonly DoubleBufferedPanel _pnlDropZone;
        private readonly LinkLabel _lnkChooseFolder;
        private readonly LinkLabel _lnkEmptyViewQueue;

        // Estado 2A: Paso 1 - Archivos y carpetas
        private readonly Panel _pnlFilesStep;
        private readonly Panel _pnlTopFilesActions;
        private readonly Panel _pnlFilesHeader;
        private readonly Panel _spacerFilesBtn;
        private readonly Button _btnAddMoreBar;
        private readonly LinkLabel _lnkFilesViewQueue;
        private readonly Label _lblFilesSummary;
        private readonly CheckBox _chkSelectAllFiles;
        private readonly Button _btnRemoveSelectedFiles;
        private readonly HashSet<string> _checkedFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _updatingFileSelection;
        private readonly ModernScrollContainer _scrollFiles;

        // Estado 2B: Paso 2 - Destinatarios ("Enviar a")
        private readonly Panel _pnlRecipientsStep;
        private readonly DoubleBufferedPanel _pnlBatchPill;
        private readonly Label _lblBatchSummary;
        private readonly LinkLabel _lnkBackToFiles;
        private readonly FlowLayoutPanel _pnlAreaChips;
        private readonly DoubleBufferedPanel _pnlSearchBox;
        private readonly TextBox _txtPeerSearch;
        private readonly Label _lblSearchPlaceholder;
        private readonly ModernScrollContainer _scrollPeers;

        // Estado 3: Enviando / Cola
        private readonly Panel _pnlSendingState;
        private readonly Panel _pnlSendingHeader;
        private readonly Label _lblSendSummary;
        private readonly LinkLabel _lnkEditBatch;
        private readonly Label _lblSendingProgressTitle;
        private readonly ModernScrollContainer _scrollQueue;

        // Pie inferior (incluye barra de progreso abajo)
        private readonly Panel _pnlFooter;
        private readonly Panel _pnlActionProgress;
        private readonly Panel _pnlProgTop;
        private readonly DoubleBufferedPanel _pnlProgressTrack;
        private readonly Label _lblProgressCaption;
        private readonly Label _lblProgressStats;
        private readonly Panel _pnlFooterControlsRow;
        private readonly Panel _pnlLockBadge;
        private readonly Panel _pnlServiceDot;
        private readonly Label _lblServiceStatus;
        private readonly Button _btnNewReceivedChip;
        private readonly Button _btnSendPill;

        public MainForm(PeerInfo profile)
        {
            _localProfile = profile;
            _queue.SetLocalProfile(_localProfile);
            _palette = ThemeManager.GetCurrentPalette();
            _batchCompletedHandler = OnQueueBatchCompleted;

            Text = UiResources.AppTitle;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Size = new Size(460, 780);
            MinimumSize = new Size(410, 640);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            AllowDrop = true;
            DoubleBuffered = true;
            Opacity = ThemeManager.AreAnimationsEnabled() ? 0.0 : 1.0;
            BackColor = _palette.WindowBg;
            ForeColor = _palette.TextPrimary;
            Font = ThemeManager.BodyFont;

            Icon loadedIcon = null;
            try
            {
                string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "onkos.ico");
                if (File.Exists(icoPath))
                {
                    loadedIcon = new Icon(icoPath);
                    Icon = loadedIcon;
                }
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("UI.MainForm", $"No se pudo cargar icono ({ex.Message}).");
            }

            // Cabecera
            _pnlHeader = new DoubleBufferedPanel
            {
                Dock = DockStyle.Top,
                Height = 68,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 12, 18, 8)
            };

            _pnlBackBtn = new DoubleBufferedPanel
            {
                Size = new Size(32, 32),
                Location = new Point(18, 17),
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand,
                TabStop = true,
                Visible = false
            };
            _pnlBackBtn.Paint += OnBackButtonPaint;
            _pnlBackBtn.Click += (s, e) => OnBackButtonClicked();
            _pnlBackBtn.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                {
                    e.Handled = true;
                    OnBackButtonClicked();
                }
            };

            _pnlLogoBtn = new DoubleBufferedPanel
            {
                Size = new Size(34, 34),
                Location = new Point(18, 16),
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand,
                TabStop = true
            };
            _pnlLogoBtn.Visible = false;

            _lblUserName = new Label
            {
                Text = UiResources.AppTitle,
                Font = ThemeManager.SectionFont,
                ForeColor = _palette.TextPrimary,
                BackColor = Color.Transparent,
                Location = new Point(60, 10),
                AutoSize = true
            };

            _lblUserArea = new Label
            {
                Text = BuildUserSubtitle(),
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Location = new Point(60, 34),
                AutoSize = true
            };

            _avatarMenu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                AutoSize = true,
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextPrimary,
                Renderer = new ModernAvatarMenuRenderer(_palette)
            };
            _avatarMenu.Items.Add("Abrir recibidos", null, (s, e) => OpenInboxFolder());
            _avatarMenu.Items.Add("Mi perfil", null, (s, e) => OpenProfileWizard());
            _avatarMenu.Items.Add("Alternar tema claro / oscuro", null, (s, e) => ToggleLightDarkTheme());
            _avatarMenu.Items.Add(new ToolStripSeparator());
            _avatarMenu.Items.Add("Configuración", null, (s, e) => OpenSettings());
            _avatarMenu.Items.Add("Ayuda", null, (s, e) => ShowHelpDialog());

            _pnlAvatarBtn = new DoubleBufferedPanel
            {
                Size = new Size(34, 34),
                Location = new Point(Math.Max(150, ClientSize.Width - 52), 17),
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand,
                TabStop = true
            };
            _pnlAvatarBtn.Paint += OnAvatarPaint;
            _pnlAvatarBtn.GotFocus += (s, e) => _pnlAvatarBtn.Invalidate();
            _pnlAvatarBtn.LostFocus += (s, e) => _pnlAvatarBtn.Invalidate();
            _pnlAvatarBtn.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                    _avatarMenu.Show(_pnlAvatarBtn, new Point(_pnlAvatarBtn.Width - _avatarMenu.PreferredSize.Width, _pnlAvatarBtn.Height + 6));
            };
            _pnlAvatarBtn.Click += (s, e) =>
            {
                int menuW = Math.Max(185, _avatarMenu.PreferredSize.Width);
                int xPos = Math.Min(0, _pnlAvatarBtn.Width - menuW);
                _avatarMenu.Show(_pnlAvatarBtn, new Point(xPos, _pnlAvatarBtn.Height + 6));
            };

            _pnlBellBtn = new DoubleBufferedPanel
            {
                Size = new Size(34, 34),
                Location = new Point(Math.Max(110, ClientSize.Width - 92), 17),
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand,
                TabStop = true
            };
            _pnlBellBtn.Paint += OnBellPaint;
            _pnlBellBtn.GotFocus += (s, e) => _pnlBellBtn.Invalidate();
            _pnlBellBtn.LostFocus += (s, e) => _pnlBellBtn.Invalidate();
            _pnlBellBtn.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                    OpenActivityWindow("Alertas");
            };
            _pnlBellBtn.Click += (s, e) => OpenActivityWindow("Alertas");

            _pnlThemeBtn = new DoubleBufferedPanel
            {
                Size = new Size(34, 34),
                Location = new Point(Math.Max(70, ClientSize.Width - 132), 17),
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand,
                TabStop = true
            };
            _pnlThemeBtn.Paint += OnThemeButtonPaint;
            _pnlThemeBtn.GotFocus += (s, e) => _pnlThemeBtn.Invalidate();
            _pnlThemeBtn.LostFocus += (s, e) => _pnlThemeBtn.Invalidate();
            _pnlThemeBtn.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                {
                    e.Handled = true;
                    ToggleLightDarkTheme();
                }
            };
            _pnlThemeBtn.Click += (s, e) => ToggleLightDarkTheme();

            var headerTip = new ToolTip();
            headerTip.SetToolTip(_pnlBackBtn, "Volver atrás");
            headerTip.SetToolTip(_pnlThemeBtn, "Cambiar entre tema claro y oscuro");

            _pnlHeader.Controls.AddRange(new Control[]
            {
                _pnlBackBtn,
                _lblUserName,
                _lblUserArea,
                _pnlThemeBtn,
                _pnlBellBtn,
                _pnlAvatarBtn
            });

            // Estado 1: Vacío
            _pnlEmptyState = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 6, 18, 10)
            };

            _pnlDropZone = new DoubleBufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand,
                TabStop = true
            };
            _pnlDropZone.Paint += OnDropZonePaint;
            _pnlDropZone.GotFocus += (s, e) => _pnlDropZone.Invalidate();
            _pnlDropZone.LostFocus += (s, e) => _pnlDropZone.Invalidate();
            _pnlDropZone.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                    PickFilesDialog();
            };
            _pnlDropZone.Click += (s, e) => PickFilesDialog();
            _pnlDropZone.DragEnter += OnDragEnter;
            _pnlDropZone.DragOver += OnDragOver;
            _pnlDropZone.DragLeave += OnDragLeave;
            _pnlDropZone.DragDrop += OnDragDrop;

            _lnkChooseFolder = new LinkLabel
            {
                Text = UiResources.ChooseFolderLink,
                Font = ThemeManager.SecondaryFont,
                LinkColor = _palette.AccentStart,
                ActiveLinkColor = _palette.AccentEnd,
                VisitedLinkColor = _palette.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                AutoSize = true,
                BackColor = Color.Transparent
            };
            _lnkChooseFolder.Click += (s, e) => PickFolderDialog();

            _lnkEmptyViewQueue = new LinkLabel
            {
                Text = "Ver cola de envíos",
                Font = ThemeManager.SecondaryFont,
                LinkColor = _palette.AccentStart,
                ActiveLinkColor = _palette.AccentEnd,
                VisitedLinkColor = _palette.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                AutoSize = true,
                BackColor = Color.Transparent,
                Visible = false
            };
            _lnkEmptyViewQueue.Click += (s, e) => EnterSendingView();

            _pnlDropZone.Controls.Add(_lnkChooseFolder);
            _pnlDropZone.Controls.Add(_lnkEmptyViewQueue);
            _pnlDropZone.Resize += (s, e) => LayoutDropZoneControls();
            _pnlEmptyState.Controls.Add(_pnlDropZone);

            // Estado 2A: Paso 1 - Archivos y carpetas
            _pnlFilesStep = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 4, 18, 6),
                Visible = false
            };

            _pnlTopFilesActions = new Panel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = _palette.WindowBg
            };

            _btnAddMoreBar = new Button
            {
                Text = "Agregar contenido",
                Dock = DockStyle.Fill,
                Height = 36,
                TabStop = true,
                Font = ThemeManager.BodyFont
            };
            ThemeManager.ConfigureSmoothButton(_btnAddMoreBar, _palette, ButtonVariant.Secondary, 10);
            _btnAddMoreBar.Paint += PaintAddContentButton;
            _btnAddMoreBar.Click += (s, e) => PickContentDialog();

            _lnkFilesViewQueue = new LinkLabel
            {
                Text = "Ver cola",
                Font = ThemeManager.SecondaryFont,
                LinkColor = _palette.AccentStart,
                ActiveLinkColor = _palette.AccentEnd,
                VisitedLinkColor = _palette.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                BackColor = Color.Transparent,
                Dock = DockStyle.Right,
                Padding = new Padding(8, 10, 4, 0),
                AutoSize = true,
                Visible = false
            };
            _lnkFilesViewQueue.Click += (s, e) => EnterSendingView();

            _spacerFilesBtn = new Panel { Dock = DockStyle.Right, Width = 6, BackColor = _palette.WindowBg };
            _pnlTopFilesActions.Controls.Add(_btnAddMoreBar);
            _pnlTopFilesActions.Controls.Add(_lnkFilesViewQueue);
            _pnlTopFilesActions.Controls.Add(_spacerFilesBtn);

            _pnlFilesHeader = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(0, 5, 0, 2), BackColor = _palette.WindowBg };
            _chkSelectAllFiles = new CheckBox
            {
                Text = "Seleccionar todos", AutoSize = true, Dock = DockStyle.Left,
                ForeColor = _palette.TextSecondary, BackColor = Color.Transparent,
                Font = ThemeManager.SecondaryFont, FlatStyle = FlatStyle.Flat,
                CheckAlign = ContentAlignment.MiddleLeft, TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(0, 0, 8, 0)
            };
            _chkSelectAllFiles.CheckedChanged += (s, e) => SetAllFileSelection(_chkSelectAllFiles.Checked);
            _btnRemoveSelectedFiles = new Button
            {
                Text = "Quitar seleccionados", AutoSize = true, Height = 24,
                Dock = DockStyle.Left, Visible = false, TabStop = true,
                Font = ThemeManager.SecondaryFont, Margin = new Padding(6, 0, 0, 0)
            };
            ThemeManager.ConfigureSmoothButton(_btnRemoveSelectedFiles, _palette, ButtonVariant.Danger, 8);
            _btnRemoveSelectedFiles.Click += (s, e) => RemoveCheckedPaths();
            var lblForSend = new Label
            {
                Text = "Archivos y carpetas seleccionados",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Left,
                AutoSize = true
            };
            _lblFilesSummary = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            _pnlFilesHeader.Controls.AddRange(new Control[] { _lblFilesSummary, lblForSend, _btnRemoveSelectedFiles, _chkSelectAllFiles });

            _scrollFiles = new ModernScrollContainer
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg
            };
            _scrollFiles.Resize += (s, e) => RebuildFileCards();

            _pnlFilesStep.Controls.Add(_scrollFiles);
            _pnlFilesStep.Controls.Add(_pnlFilesHeader);
            _pnlFilesStep.Controls.Add(_pnlTopFilesActions);

            // Estado 2B: Paso 2 - Destinatarios ("Enviar a")
            _pnlRecipientsStep = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 4, 18, 6),
                Visible = false
            };

            _pnlBatchPill = new DoubleBufferedPanel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = _palette.WindowBg,
                Padding = new Padding(12, 8, 12, 8)
            };
            _pnlBatchPill.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var winBrush = new SolidBrush(_palette.WindowBg))
                    e.Graphics.FillRectangle(winBrush, _pnlBatchPill.ClientRectangle);

                var r = new RectangleF(0.5F, 0.5F, _pnlBatchPill.Width - 1F, _pnlBatchPill.Height - 1F);
                using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 10F))
                using (var bg = new SolidBrush(_palette.ElevatedSurfaceBg))
                {
                    e.Graphics.FillPath(bg, gp);
                }
            };

            _lblBatchSummary = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextPrimary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Left,
                AutoSize = true
            };

            _lnkBackToFiles = new LinkLabel
            {
                Text = "← Cambiar archivos",
                Font = ThemeManager.SecondaryFont,
                BackColor = Color.Transparent,
                LinkColor = _palette.AccentStart,
                ActiveLinkColor = _palette.AccentEnd,
                VisitedLinkColor = _palette.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            _lnkBackToFiles.Click += (s, e) =>
            {
                _isRecipientStep = false;
                SyncVisualState();
            };
            _pnlBatchPill.Controls.AddRange(new Control[] { _lblBatchSummary, _lnkBackToFiles });

            var lblSendTo = new Label
            {
                Text = "Enviar a",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Top,
                Height = 24,
                Padding = new Padding(0, 8, 0, 0)
            };

            var pnlSearchWrap = new Panel
            {
                Dock = DockStyle.Top,
                Height = 40,
                Padding = new Padding(0, 2, 0, 6),
                BackColor = _palette.WindowBg
            };

            _pnlSearchBox = new DoubleBufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg
            };
            _pnlSearchBox.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var winBrush = new SolidBrush(_palette.WindowBg))
                    e.Graphics.FillRectangle(winBrush, _pnlSearchBox.ClientRectangle);

                var r = new RectangleF(0.5F, 0.5F, _pnlSearchBox.Width - 1F, _pnlSearchBox.Height - 1F);
                using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 11F))
                using (var b = new SolidBrush(_palette.SurfaceBg))
                using (var pen = new Pen(_txtPeerSearch.Focused ? _palette.AccentStart : _palette.BorderSoft, 1F))
                {
                    e.Graphics.FillPath(b, gp);
                    e.Graphics.DrawPath(pen, gp);
                }
                LineIcons.DrawIcon(e.Graphics, LineIconKind.Search, new Rectangle(10, 7, 18, 18), _palette.TextSecondary, 1.6F);
            };

            _txtPeerSearch = new TextBox
            {
                Location = new Point(34, 7),
                Size = new Size(340, 20),
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextPrimary,
                BorderStyle = BorderStyle.None,
                Font = ThemeManager.BodyFont,
                TabStop = true
            };
            _lblSearchPlaceholder = new Label
            {
                Text = "Buscar por nombre de persona, área o IP...",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = _palette.SurfaceBg,
                Location = new Point(34, 8),
                AutoSize = true,
                Cursor = Cursors.IBeam
            };
            _lblSearchPlaceholder.Click += (s, e) => _txtPeerSearch.Focus();

            _txtPeerSearch.GotFocus += (s, e) => _pnlSearchBox.Invalidate();
            _txtPeerSearch.LostFocus += (s, e) => _pnlSearchBox.Invalidate();
            _txtPeerSearch.TextChanged += (s, e) =>
            {
                _lblSearchPlaceholder.Visible = string.IsNullOrEmpty(_txtPeerSearch.Text);
                RebuildPeerCards();
            };

            _pnlSearchBox.Resize += (s, e) =>
            {
                _txtPeerSearch.Width = Math.Max(100, _pnlSearchBox.Width - 46);
            };
            _pnlSearchBox.Controls.Add(_txtPeerSearch);
            _pnlSearchBox.Controls.Add(_lblSearchPlaceholder);
            pnlSearchWrap.Controls.Add(_pnlSearchBox);

            _pnlAreaChips = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                AutoScroll = false,
                Padding = new Padding(0, 2, 0, 4),
                BackColor = _palette.WindowBg
            };
            _pnlAreaChips.Resize += (s, e) => RebuildAreaChips();

            _scrollPeers = new ModernScrollContainer
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg
            };
            _scrollPeers.Resize += (s, e) => RebuildPeerCards();

            _pnlRecipientsStep.Controls.Add(_scrollPeers);
            _pnlRecipientsStep.Controls.Add(_pnlAreaChips);
            _pnlRecipientsStep.Controls.Add(pnlSearchWrap);
            _pnlRecipientsStep.Controls.Add(lblSendTo);
            _pnlRecipientsStep.Controls.Add(_pnlBatchPill);

            // Estado 3: Enviando / Cola
            _pnlSendingState = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 4, 18, 8),
                Visible = false
            };

            var pnlBatchBanner = new DoubleBufferedPanel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = _palette.WindowBg,
                Padding = new Padding(12, 8, 12, 8)
            };
            pnlBatchBanner.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var winBrush = new SolidBrush(_palette.WindowBg))
                    e.Graphics.FillRectangle(winBrush, pnlBatchBanner.ClientRectangle);

                var r = new RectangleF(0.5F, 0.5F, pnlBatchBanner.Width - 1F, pnlBatchBanner.Height - 1F);
                using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 10F))
                using (var bg = new SolidBrush(_palette.ElevatedSurfaceBg))
                {
                    e.Graphics.FillPath(bg, gp);
                }
            };
            _lblSendSummary = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextPrimary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Left,
                AutoSize = true
            };
            _lnkEditBatch = new LinkLabel
            {
                Text = "Nuevo envío",
                Font = ThemeManager.SecondaryFont,
                BackColor = Color.Transparent,
                LinkColor = _palette.AccentStart,
                ActiveLinkColor = _palette.AccentEnd,
                VisitedLinkColor = _palette.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            _lnkEditBatch.Click += (s, e) => ExitSendingViewToNewSend();
            pnlBatchBanner.Controls.AddRange(new Control[] { _lblSendSummary, _lnkEditBatch });

            _pnlSendingHeader = new Panel { Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0), BackColor = _palette.WindowBg };
            var lblSendingLabel = new Label
            {
                Text = "Cola de envío",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Left,
                AutoSize = true
            };
            _lblSendingProgressTitle = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            _pnlSendingHeader.Controls.AddRange(new Control[] { lblSendingLabel, _lblSendingProgressTitle });

            _scrollQueue = new ModernScrollContainer
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg
            };
            _scrollQueue.Resize += (s, e) => SyncQueueCards(forceRebuild: true);

            _pnlSendingState.Controls.Add(_scrollQueue);
            _pnlSendingState.Controls.Add(_pnlSendingHeader);
            _pnlSendingState.Controls.Add(pnlBatchBanner);

            // Pie inferior con barra de progreso en la parte inferior
            _pnlFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 104,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 4, 18, 10)
            };

            _pnlActionProgress = new Panel
            {
                Dock = DockStyle.Top,
                Height = 44,
                BackColor = _palette.WindowBg,
                Padding = new Padding(9, 5, 9, 5)
            };

            _pnlProgTop = new Panel
            {
                Dock = DockStyle.Top,
                Height = 17,
                BackColor = Color.Transparent
            };

            _lblProgressCaption = new Label
            {
                Text = "Listo",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Dock = DockStyle.Left,
                AutoSize = true
            };

            _lblProgressStats = new Label
            {
                Text = "0%",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.AccentStart,
                BackColor = Color.Transparent,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            _pnlProgTop.Controls.AddRange(new Control[] { _lblProgressCaption, _lblProgressStats });

            _pnlProgressTrack = new DoubleBufferedPanel
            {
                Dock = DockStyle.Fill,
                Height = 10,
                BackColor = Color.Transparent
            };
            _pnlProgressTrack.Paint += OnProgressTrackPaint;
            _pnlActionProgress.Paint += OnActionProgressPaint;

            _pnlActionProgress.Controls.Add(_pnlProgressTrack);
            _pnlActionProgress.Controls.Add(_pnlProgTop);

            _pnlFooterControlsRow = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg
            };

            _pnlLockBadge = new DoubleBufferedPanel
            {
                Size = new Size(18, 18),
                Location = new Point(0, 16),
                BackColor = _palette.WindowBg,
                Cursor = Cursors.Hand
            };
            _pnlLockBadge.Paint += (s, e) => LineIcons.DrawIcon(e.Graphics, LineIconKind.Lock, new Rectangle(1, 1, 16, 16), _palette.TextSecondary, 1.5F);
            var tip = new ToolTip();
            tip.SetToolTip(_pnlLockBadge, "Conexión cifrada TLS 1.2");

            _pnlServiceDot = new DoubleBufferedPanel
            {
                Size = new Size(8, 8),
                Location = new Point(24, 21),
                BackColor = _palette.WindowBg
            };
            _pnlServiceDot.Paint += OnServiceDotPaint;

            _lblServiceStatus = new Label
            {
                Text = "Servicio activo",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                BackColor = Color.Transparent,
                Location = new Point(36, 16),
                AutoSize = true
            };

            _btnNewReceivedChip = new Button
            {
                Text = string.Empty,
                Size = new Size(88, 30),
                Location = new Point(122, 10),
                Visible = false,
                TabStop = true
            };
            ThemeManager.ConfigureSmoothButton(_btnNewReceivedChip, _palette, ButtonVariant.Secondary, 15);
            _btnNewReceivedChip.Click += (s, e) => OpenActivityWindow("Recibidos");

            _btnSendPill = new Button
            {
                Text = UiResources.SendBaseText,
                Size = new Size(196, 40),
                Location = new Point(Math.Max(208, _pnlFooterControlsRow.Width - 196), 6),
                Enabled = false,
                TabStop = true
            };
            ThemeManager.ConfigureSmoothButton(_btnSendPill, _palette, ButtonVariant.Primary, 20);
            _btnSendPill.Click += BtnSendPill_Click;

            _pnlFooterControlsRow.Controls.AddRange(new Control[]
            {
                _pnlLockBadge,
                _pnlServiceDot,
                _lblServiceStatus,
                _btnNewReceivedChip,
                _btnSendPill
            });
            _pnlFooterControlsRow.Resize += (s, e) => LayoutChromeControls();

            _pnlFooter.Controls.Add(_pnlFooterControlsRow);
            _pnlFooter.Controls.Add(_pnlActionProgress);

            // Bandeja del sistema
            _trayMenu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextPrimary,
                Renderer = new ModernAvatarMenuRenderer(_palette)
            };
            _trayMenu.Items.Add("Abrir " + UiResources.AppTitle, null, (s, e) => BringToFrontFromSecondInstance());
            _trayMenu.Items.Add("Abrir recibidos", null, (s, e) => OpenInboxFolder());
            _trayMenu.Items.Add("Actividad", null, (s, e) => OpenActivityWindow("Recibidos"));
            _trayMenu.Items.Add("Alternar tema claro / oscuro", null, (s, e) => ToggleLightDarkTheme());
            _trayMenu.Items.Add("Configuración", null, (s, e) => OpenSettings());
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Salir de ONKOS", null, (s, e) =>
            {
                _allowExit = true;
                Close();
            });

            _trayIcon = new NotifyIcon
            {
                Icon = loadedIcon ?? SystemIcons.Application,
                Text = UiResources.AppTitle,
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => BringToFrontFromSecondInstance();

            _fadeTimer = new System.Windows.Forms.Timer { Interval = 18 };
            _fadeTimer.Tick += OnFadeTick;

            _liveSyncTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _liveSyncTimer.Tick += OnLiveSyncTimerTick;

            _discovery.PeersUpdated += OnDiscoveryPeersUpdated;
            _queue.QueueChanged += OnQueueChanged;
            _queue.BatchCompleted += _batchCompletedHandler;

            KeyDown += OnMainFormKeyDown;
            DragEnter += OnDragEnter;
            DragOver += OnDragOver;
            DragDrop += OnDragDrop;
            Resize += (s, e) => LayoutChromeControls();
            Load += OnMainFormLoad;
            FormClosing += OnMainFormClosing;
            FormClosed += OnMainFormClosed;

            Controls.Add(_pnlEmptyState);
            Controls.Add(_pnlFilesStep);
            Controls.Add(_pnlRecipientsStep);
            Controls.Add(_pnlSendingState);
            Controls.Add(_pnlFooter);
            Controls.Add(_pnlHeader);

            LayoutChromeControls();
            SyncVisualState();
            LayoutDropZoneControls();
            UpdateActionProgressBar(0, string.Empty, "Listo");
        }

        private Bitmap GetNativeShellIconBitmap(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            bool isDir = Directory.Exists(path);
            string key = isDir ? "<DIR>" : Path.GetExtension(path).ToLowerInvariant();
            if (string.IsNullOrEmpty(key))
                key = "<FILE>";

            if (_shellIconCache.TryGetValue(key, out Bitmap cached) && cached != null)
                return cached;

            try
            {
                SHFILEINFO shfi = new SHFILEINFO();
                uint flags = SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES;
                uint attrs = isDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;

                IntPtr res = SHGetFileInfo(path, attrs, ref shfi, (uint)Marshal.SizeOf(shfi), flags);
                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                {
                    Bitmap bmp;
                    using (Icon tempIcon = Icon.FromHandle(shfi.hIcon))
                    {
                        bmp = tempIcon.ToBitmap();
                    }
                    DestroyIcon(shfi.hIcon);
                    _shellIconCache[key] = bmp;
                    return bmp;
                }
            }
            catch
            {
            }

            return null;
        }

        private void OnLogoButtonClicked()
        {
            if (_isSendingMode)
                ExitSendingViewToNewSend();
            else
                PickFilesDialog();
        }

        private void ToggleLightDarkTheme()
        {
            AppThemeMode nextMode = _palette.EffectiveMode == AppThemeMode.Dark
                ? AppThemeMode.Light
                : AppThemeMode.Dark;
            try { ThemeManager.SaveMode(nextMode); }
            catch { }
            _palette = ThemeManager.GetPalette(nextMode);
            ApplyPaletteToMain();
        }

        private void OnLogoButtonPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlLogoBtn.ClientRectangle);

            var logoRect = new RectangleF(1, 1, 32, 32);
            using (GraphicsPath path = ThemeManager.CreateRoundedRectangle(logoRect, 9F))
            using (var grad = new LinearGradientBrush(logoRect, _palette.AccentStart, _palette.AccentEnd, LinearGradientMode.Horizontal))
            {
                e.Graphics.FillPath(grad, path);
            }
            using (var pen = new Pen(Color.White, 1.9F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                e.Graphics.DrawLine(pen, 10, 14, 23, 14);
                e.Graphics.DrawLine(pen, 19, 10, 23, 14);
                e.Graphics.DrawLine(pen, 19, 18, 23, 14);

                e.Graphics.DrawLine(pen, 24, 21, 11, 21);
                e.Graphics.DrawLine(pen, 15, 17, 11, 21);
                e.Graphics.DrawLine(pen, 15, 25, 11, 21);
            }
        }

        private void OnThemeButtonPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlThemeBtn.ClientRectangle);

            var rect = new RectangleF(1, 1, 32, 32);
            using (var brush = new SolidBrush(_palette.ElevatedSurfaceBg))
            using (var pen = new Pen(_pnlThemeBtn.Focused ? _palette.AccentStart : _palette.BorderSoft, _pnlThemeBtn.Focused ? 1.5F : 1F))
            {
                e.Graphics.FillEllipse(brush, rect);
                e.Graphics.DrawEllipse(pen, rect);
            }

            bool isDark = _palette.EffectiveMode == AppThemeMode.Dark;
            using (var iconPen = new Pen(_palette.TextPrimary, 1.65F) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (isDark)
                {
                    e.Graphics.DrawEllipse(iconPen, 12.5F, 12.5F, 9F, 9F);
                    e.Graphics.DrawLine(iconPen, 17, 7, 17, 9.5F);
                    e.Graphics.DrawLine(iconPen, 17, 24.5F, 17, 27);
                    e.Graphics.DrawLine(iconPen, 7, 17, 9.5F, 17);
                    e.Graphics.DrawLine(iconPen, 24.5F, 17, 27, 17);
                }
                else
                {
                    using (var moonPath = new GraphicsPath())
                    {
                        moonPath.AddArc(10F, 10F, 14F, 14F, 40F, 260F);
                        moonPath.AddArc(14F, 9F, 11F, 12F, 260F, -220F);
                        moonPath.CloseFigure();
                        using (var moonBrush = new SolidBrush(_palette.TextPrimary))
                            e.Graphics.FillPath(moonBrush, moonPath);
                    }
                }
            }
        }

        private void OnBackButtonPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlBackBtn.ClientRectangle);

            var rect = new RectangleF(1, 1, 30, 30);
            using (var brush = new SolidBrush(_palette.ElevatedSurfaceBg))
            using (var pen = new Pen(_pnlBackBtn.Focused ? _palette.AccentStart : _palette.BorderSoft, 1F))
            {
                e.Graphics.FillEllipse(brush, rect);
                e.Graphics.DrawEllipse(pen, rect);
            }

            using (var arrowPen = new Pen(_palette.TextPrimary, 1.8F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                e.Graphics.DrawLine(arrowPen, 20, 16, 12, 16);
                e.Graphics.DrawLine(arrowPen, 16, 12, 12, 16);
                e.Graphics.DrawLine(arrowPen, 16, 20, 12, 16);
            }
        }

        private void OnBackButtonClicked()
        {
            if (_isSendingMode)
            {
                ExitSendingViewToNewSend();
                return;
            }
            if (_isRecipientStep)
            {
                _isRecipientStep = false;
                SyncVisualState();
            }
        }

        private void SyncBackButtonVisibility()
        {
            if (_pnlBackBtn == null || _pnlLogoBtn == null || _lblUserName == null || _lblUserArea == null)
                return;

            bool showBack = _isSendingMode || _isRecipientStep;
            _pnlBackBtn.Visible = showBack;
            _pnlBackBtn.BackColor = _palette.WindowBg;

            if (showBack)
            {
                _lblUserName.Location = new Point(60, 10);
                _lblUserArea.Location = new Point(60, 34);
            }
            else
            {
                _lblUserName.Location = new Point(18, 10);
                _lblUserArea.Location = new Point(18, 34);
            }
            _pnlBackBtn.Invalidate();
        }

        private void OnActionProgressPaint(object sender, PaintEventArgs e)
        {
            if (_pnlActionProgress == null || _pnlActionProgress.Width <= 2 || _pnlActionProgress.Height <= 2)
                return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF bounds = new RectangleF(0.5F, 0.5F, _pnlActionProgress.Width - 1F, _pnlActionProgress.Height - 1F);
            using (GraphicsPath path = ThemeManager.CreateRoundedRectangle(bounds, 11F))
            using (var fill = new SolidBrush(_palette.ElevatedSurfaceBg))
            using (var border = new Pen(_palette.BorderSoft, 1F))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }
        }

        private void OnProgressTrackPaint(object sender, PaintEventArgs e)
        {
            if (_pnlProgressTrack == null)
                return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlProgressTrack.ClientRectangle);

            int w = _pnlProgressTrack.Width;
            int h = _pnlProgressTrack.Height;
            if (w <= 2 || h <= 2)
                return;

            var trackRect = new RectangleF(0.5F, 0.5F, w - 1F, h - 1F);
            float radius = h / 2F;

            using (GraphicsPath trackPath = ThemeManager.CreateRoundedRectangle(trackRect, radius))
            using (var trackBrush = new SolidBrush(_palette.SurfaceBg))
            using (var borderPen = new Pen(Color.FromArgb(110, _palette.BorderSoft), 0.8F))
            {
                e.Graphics.FillPath(trackBrush, trackPath);
                e.Graphics.DrawPath(borderPen, trackPath);
            }

            int pct = Math.Max(0, Math.Min(100, _actionProgressPct));
            if (pct > 0)
            {
                float fillW = Math.Max(radius * 2F, (w * pct) / 100F);
                fillW = Math.Min(w - 1F, fillW);
                var fillRect = new RectangleF(1F, 1F, Math.Max(1F, fillW - 1F), h - 2F);
                using (GraphicsPath fillPath = ThemeManager.CreateRoundedRectangle(fillRect, Math.Max(1F, radius - 1F)))
                using (var grad = new LinearGradientBrush(
                    new RectangleF(0, 0, Math.Max(10F, fillW), Math.Max(4F, h)),
                    _palette.AccentStart,
                    _palette.AccentEnd,
                    LinearGradientMode.Horizontal))
                {
                    e.Graphics.FillPath(grad, fillPath);
                }
            }
        }

        private void UpdateActionProgressBar(int pct, string etaText, string captionText)
        {
            if (IsDisposed || Disposing)
                return;

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => UpdateActionProgressBar(pct, etaText, captionText))); }
                catch (ObjectDisposedException) { }
                return;
            }

            _actionProgressPct = Math.Max(0, Math.Min(100, pct));
            _actionProgressEta = etaText ?? string.Empty;
            _actionProgressLabel = captionText ?? "Listo";

            _lblProgressCaption.Text = _actionProgressLabel;
            _lblProgressStats.Text = string.IsNullOrWhiteSpace(_actionProgressEta)
                ? $"{_actionProgressPct}%"
                : $"{_actionProgressPct}% · {_actionProgressEta}";

            _pnlProgressTrack.Invalidate();
        }

        private async Task CompleteAndResetProgressAsync(string finishedLabel)
        {
            if (_isResettingProgress || _batchAlreadyReset || IsDisposed || Disposing)
                return;

            _isResettingProgress = true;
            try
            {
                UpdateActionProgressBar(100, "0 s", finishedLabel);
                await Task.Delay(700).ConfigureAwait(true);
                _batchAlreadyReset = true;
                UpdateActionProgressBar(0, string.Empty, "Listo");
            }
            finally
            {
                _isResettingProgress = false;
            }
        }

        private static string FormatEtaSeconds(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0.2)
                return "menos de 1 s";
            if (seconds < 60.0)
                return $"faltan {(int)Math.Ceiling(seconds)} s";
            TimeSpan ts = TimeSpan.FromSeconds(Math.Ceiling(seconds));
            if (ts.TotalHours >= 1.0)
                return $"faltan {(int)ts.TotalHours} h {ts.Minutes} m";
            return $"faltan {ts.Minutes} m {ts.Seconds:D2} s";
        }

        private static void RunFireAndForget(Task task, string context)
        {
            if (task == null)
                return;

            task.ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                {
                    Exception ex = t.Exception.GetBaseException();
                    FileLogger.Instance.Warn("UI.Task", $"Error en '{context}': {ex.Message}");
                }
            }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private static void DisposeAndClearControls(Control container)
        {
            if (container == null)
                return;
            var old = new List<Control>();
            foreach (Control c in container.Controls)
                old.Add(c);
            container.Controls.Clear();
            foreach (Control c in old)
                c.Dispose();
        }

        private void LayoutChromeControls()
        {
            int w = ClientSize.Width;
            if (_pnlAvatarBtn != null)
                _pnlAvatarBtn.Location = new Point(Math.Max(150, w - 52), 17);
            if (_pnlBellBtn != null)
                _pnlBellBtn.Location = new Point(Math.Max(110, w - 92), 17);
            if (_pnlThemeBtn != null)
                _pnlThemeBtn.Location = new Point(Math.Max(70, w - 132), 17);

            int rowW = (_pnlFooterControlsRow != null && _pnlFooterControlsRow.ClientSize.Width > 0)
                ? _pnlFooterControlsRow.ClientSize.Width
                : Math.Max(200, w - 36);

            int leftReserve = (_btnNewReceivedChip != null && _btnNewReceivedChip.Visible) ? 214 : 126;
            if (_btnSendPill != null)
            {
                int avail = Math.Max(110, rowW - leftReserve);
                int pillW = Math.Min(205, avail);
                _btnSendPill.Size = new Size(pillW, 40);
                _btnSendPill.Location = new Point(Math.Max(0, rowW - pillW), 6);
            }
        }

        private List<PeerInfo> LoadDeduplicatedPeers()
        {
            // La misma máquina puede anunciarse varias veces (por interfaces/redescubrimiento)
            // o conservar contactos antiguos con una huella anterior. En la lista visual
            // debe existir una sola tarjeta por IP; se conserva el registro más reciente.
            var byIp = new Dictionary<string, PeerInfo>(StringComparer.OrdinalIgnoreCase);
            var withoutIp = new Dictionary<string, PeerInfo>(StringComparer.OrdinalIgnoreCase);

            Action<PeerInfo> addOrMerge = peer =>
            {
                if (peer == null || string.IsNullOrWhiteSpace(peer.FullName))
                    return;

                string ip = (peer.IPv4 ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    if (!byIp.TryGetValue(ip, out PeerInfo current))
                    {
                        byIp[ip] = peer;
                        return;
                    }

                    // Priorizar la información viva/reciente y no perder una huella conocida.
                    PeerInfo preferred = peer.LastSeenUtc >= current.LastSeenUtc ? peer : current;
                    PeerInfo other = ReferenceEquals(preferred, peer) ? current : peer;
                    if (string.IsNullOrWhiteSpace(preferred.FullName)) preferred.FullName = other.FullName;
                    if (string.IsNullOrWhiteSpace(preferred.Area)) preferred.Area = other.Area;
                    if (string.IsNullOrWhiteSpace(preferred.MachineName)) preferred.MachineName = other.MachineName;
                    if (string.IsNullOrWhiteSpace(preferred.FingerprintSha256)) preferred.FingerprintSha256 = other.FingerprintSha256;
                    if (preferred.LastSeenUtc == DateTime.MinValue) preferred.LastSeenUtc = other.LastSeenUtc;
                    byIp[ip] = preferred;
                    return;
                }

                string identity = ((peer.MachineName ?? string.Empty).Trim() + "|" +
                    (peer.FullName ?? string.Empty).Trim()).ToUpperInvariant();
                if (identity == "|") return;
                if (!withoutIp.TryGetValue(identity, out PeerInfo existing) ||
                    peer.LastSeenUtc >= existing.LastSeenUtc)
                    withoutIp[identity] = peer;
            };

            foreach (PeerInfo peer in _discovery.GetPeers())
                addOrMerge(peer);

            foreach (AddressBookEntry entry in AddressBookStore.LoadAll())
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.IPv4)) continue;
                string ip = entry.IPv4.Trim();
                addOrMerge(new PeerInfo
                {
                    FullName = string.IsNullOrWhiteSpace(entry.FullName) ? ("Equipo " + ip) : entry.FullName.Trim(),
                    Area = string.IsNullOrWhiteSpace(entry.Area) ? (entry.GroupName ?? string.Empty) : entry.Area,
                    IPv4 = ip,
                    MachineName = ip,
                    FingerprintSha256 = string.Empty,
                    LastSeenUtc = DateTime.MinValue
                });
            }

            return byIp.Values.Concat(withoutIp.Values)
                .OrderBy(p => p.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool IsPeerOnline(PeerInfo peer)
        {
            if (peer == null || peer.LastSeenUtc == DateTime.MinValue)
                return false;
            return (DateTime.UtcNow - peer.LastSeenUtc).TotalSeconds <= 60;
        }

        private static string BuildJobKey(TransferJob job)
        {
            if (job == null)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(job.JobId))
                return job.JobId;
            return (job.ItemName ?? string.Empty) + "|" + (job.TargetLabel ?? string.Empty);
        }

        private void OnFadeTick(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing)
                return;
            if (!ThemeManager.AreAnimationsEnabled() || Opacity >= 1.0)
            {
                Opacity = 1.0;
                _fadeTimer.Stop();
                return;
            }
            Opacity = Math.Min(1.0, Opacity + 0.16);
        }

        private void OnBellPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlBellBtn.ClientRectangle);

            if (_pnlBellBtn.Focused)
            {
                using (var focusPen = new Pen(_palette.AccentStart, 1.5F))
                {
                    e.Graphics.DrawEllipse(focusPen, 1, 1, 31, 31);
                }
            }
            LineIcons.DrawIcon(e.Graphics, LineIconKind.Bell, new Rectangle(5, 5, 24, 24), _palette.TextPrimary, 1.7F);
            if (_hasUnreadNotifications)
            {
                using (var dotBrush = new SolidBrush(_palette.AccentStart))
                {
                    e.Graphics.FillEllipse(dotBrush, 22, 5, 8, 8);
                }
            }
        }

        private void OnAvatarPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlAvatarBtn.ClientRectangle);

            var rect = new RectangleF(1, 1, 32, 32);
            using (var brush = new SolidBrush(_palette.ElevatedSurfaceBg))
            using (var pen = new Pen(_pnlAvatarBtn.Focused ? _palette.AccentStart : _palette.BorderSoft, _pnlAvatarBtn.Focused ? 1.5F : 1F))
            {
                e.Graphics.FillEllipse(brush, rect);
                e.Graphics.DrawEllipse(pen, rect);
            }

            string initials = GetInitials(_localProfile != null ? _localProfile.FullName : UiResources.AppTitle);
            Size textSize = TextRenderer.MeasureText(e.Graphics, initials, ThemeManager.AvatarFont, Size.Empty, TextFormatFlags.NoPadding);
            float tx = rect.X + (rect.Width - textSize.Width) / 2F;
            float ty = rect.Y + (rect.Height - textSize.Height) / 2F;

            TextRenderer.DrawText(
                e.Graphics,
                initials,
                ThemeManager.AvatarFont,
                new Point((int)Math.Round(tx), (int)Math.Round(ty)),
                _palette.TextPrimary,
                TextFormatFlags.NoPadding);
        }

        private void OnServiceDotPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlServiceDot.ClientRectangle);

            Color c = IsServiceRunning() ? _palette.StatusSuccess : _palette.StatusWarning;
            using (var b = new SolidBrush(c))
            {
                e.Graphics.FillEllipse(b, 0, 0, 8, 8);
            }
        }

        private void OnDropZonePaint(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var winBrush = new SolidBrush(_palette.WindowBg))
                e.Graphics.FillRectangle(winBrush, _pnlDropZone.ClientRectangle);

            RectangleF r = new RectangleF(1, 1, _pnlDropZone.Width - 2, _pnlDropZone.Height - 2);
            Color fill = _isDragHovering ? _palette.HoverSurfaceBg : _palette.SurfaceBg;
            using (GraphicsPath path = ThemeManager.CreateRoundedRectangle(r, 18F))
            {
                using (var bg = new SolidBrush(fill))
                {
                    e.Graphics.FillPath(bg, path);
                }
                Color borderColor = (_isDragHovering || _pnlDropZone.Focused) ? _palette.AccentStart : _palette.BorderSoft;
                using (var pen = new Pen(borderColor, (_isDragHovering || _pnlDropZone.Focused) ? 1.8F : 1.2F))
                {
                    pen.DashStyle = DashStyle.Dash;
                    pen.DashPattern = new float[] { 5F, 4F };
                    e.Graphics.DrawPath(pen, path);
                }
            }

            int cx = _pnlDropZone.Width / 2;
            int cy = _pnlDropZone.Height / 2;

            var badgeRect = new RectangleF(cx - 24, cy - 76, 48, 48);
            using (GraphicsPath bPath = ThemeManager.CreateRoundedRectangle(badgeRect, 14F))
            using (var bBrush = new SolidBrush(_palette.ElevatedSurfaceBg))
            {
                e.Graphics.FillPath(bBrush, bPath);
            }
            using (var pen = new Pen(_palette.AccentStart, 1.8F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                e.Graphics.DrawLine(pen, cx, cy - 42, cx, cy - 62);
                e.Graphics.DrawLine(pen, cx - 7, cy - 55, cx, cy - 62);
                e.Graphics.DrawLine(pen, cx + 7, cy - 55, cx, cy - 62);
            }

            TextRenderer.DrawText(
                e.Graphics,
                UiResources.DropPromptTitle,
                ThemeManager.SectionFont,
                new Rectangle(20, cy - 12, _pnlDropZone.Width - 40, 28),
                _palette.TextPrimary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            string prefix = UiResources.DropPromptPrefix;
            string linkText = _lnkChooseFolder != null ? _lnkChooseFolder.Text : UiResources.ChooseFolderLink;
            Size prefixSize = TextRenderer.MeasureText(e.Graphics, prefix, ThemeManager.SecondaryFont, Size.Empty, TextFormatFlags.NoPadding);
            Size linkSize = TextRenderer.MeasureText(e.Graphics, linkText, ThemeManager.SecondaryFont, Size.Empty, TextFormatFlags.NoPadding);
            int totalLineW = prefixSize.Width + 4 + linkSize.Width;
            int startX = cx - (totalLineW / 2);

            TextRenderer.DrawText(
                e.Graphics,
                prefix,
                ThemeManager.SecondaryFont,
                new Rectangle(startX, cy + 17, prefixSize.Width + 4, 20),
                _palette.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            if (_lnkChooseFolder != null)
            {
                _lnkChooseFolder.BackColor = fill;
                _lnkChooseFolder.Location = new Point(startX + prefixSize.Width + 4, cy + 19);
            }
            if (_lnkEmptyViewQueue != null)
            {
                _lnkEmptyViewQueue.BackColor = fill;
                _lnkEmptyViewQueue.Location = new Point(cx - (_lnkEmptyViewQueue.Width / 2), cy + 52);
            }
        }

        private void LayoutDropZoneControls()
        {
            if (_pnlDropZone == null)
                return;
            _pnlDropZone.Invalidate();
        }

        private void OnMainFormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.O)
            {
                e.Handled = true;
                PickFilesDialog();
            }
            else if (e.Control && e.KeyCode == Keys.Enter && _btnSendPill.Enabled && !_isSendingMode)
            {
                e.Handled = true;
                BtnSendPill_Click(this, EventArgs.Empty);
            }
            else if (e.KeyCode == Keys.F1)
            {
                e.Handled = true;
                ShowHelpDialog();
            }
        }

        private void ShowHelpDialog()
        {
            ModernAlertDialog.ShowInfo(this, "Ayuda rápida", UiResources.HelpMessage);
        }

        private void OpenInboxFolder()
        {
            try
            {
                string folder = AppSettingsStore.GetInboxFolder();
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    Directory.CreateDirectory(folder);
                    Process.Start("explorer.exe", folder);
                }
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("UI.MainForm", $"No se pudo abrir carpeta de recibidos ({ex.Message}).");
                ModernAlertDialog.ShowError(this, "No se pudo abrir la carpeta", ex.Message);
            }
        }

        private void OnMainFormLoad(object sender, EventArgs e)
        {
            _queue.EnsureStarted();
            _discovery.Start(_localProfile);
            RefreshPeersAndAreas();

            List<NotificationRecord> existingUnread = NotificationCenterStore.GetAll(onlyUnread: true);
            NotificationRecord latestUnread = existingUnread.FirstOrDefault();
            if (latestUnread != null &&
                (DateTime.Now - latestUnread.TimestampLocal) > TimeSpan.FromMinutes(10))
            {
                // Suppress stale notifications, but deliver recent receipts that arrived
                // while the user session/notification agent was not yet running.
                _lastShownNotificationId = latestUnread.Id;
            }
            else
            {
                _lastShownNotificationId = string.Empty;
            }

            RefreshActivityBadge(showToastForNew: true);
            _fadeTimer.Start();
            _liveSyncTimer.Start();
        }

        private void OnMainFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_allowExit || e.CloseReason != CloseReason.UserClosing)
                return;

            // Keep the receiver notification agent alive when the user closes the
            // main window. Exit remains available explicitly from the tray menu.
            e.Cancel = true;
            Hide();
            try
            {
                _trayIcon.ShowBalloonTip(
                    2500,
                    UiResources.AppTitle,
                    "ONKOS seguirá activo en la bandeja y continuará recibiendo archivos.",
                    ToolTipIcon.Info);
            }
            catch
            {
            }
        }

        private void OnMainFormClosed(object sender, FormClosedEventArgs e)
        {
            _fadeTimer.Stop();
            _fadeTimer.Dispose();
            _liveSyncTimer.Stop();
            _liveSyncTimer.Dispose();

            foreach (Bitmap bmp in _shellIconCache.Values)
            {
                try { bmp?.Dispose(); }
                catch { }
            }
            _shellIconCache.Clear();

            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayMenu.Dispose();
            _avatarMenu.Dispose();

            try { _uiCts.Cancel(); }
            catch (ObjectDisposedException) { }

            _discovery.PeersUpdated -= OnDiscoveryPeersUpdated;
            _queue.QueueChanged -= OnQueueChanged;
            _queue.BatchCompleted -= _batchCompletedHandler;

            _discovery.Dispose();
            _queue.Dispose();
            _uiCts.Dispose();
        }

        private void OnLiveSyncTimerTick(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing)
                return;

            RefreshActivityBadge(showToastForNew: true);
            _pnlServiceDot.Invalidate();
            _lblServiceStatus.Text = IsServiceRunning() ? "Servicio activo" : "Servicio en pausa";

            if (_isSendingMode)
            {
                SyncQueueCards(forceRebuild: false);
                SyncSendProgressFromQueue();
            }
            else if (!_isLoadingFiles && !_isResettingProgress && _actionProgressPct > 0)
            {
                UpdateActionProgressBar(0, string.Empty, "Listo");
            }
        }

        private void SyncSendProgressFromQueue()
        {
            if (_isResettingProgress || _batchAlreadyReset)
                return;

            List<TransferJob> jobs = _queue.GetSnapshot();
            if (jobs.Count == 0)
            {
                UpdateActionProgressBar(0, string.Empty, "Listo");
                return;
            }

            long total = jobs.Sum(j => Math.Max(0L, j.TotalBytes));
            long sent = jobs.Sum(j => Math.Max(0L, j.SentBytes));
            bool anyActive = jobs.Any(j => j.State == QueueJobState.Running || j.State == QueueJobState.Queued || j.State == QueueJobState.Paused);

            int pct;
            if (total > 0L)
                pct = (int)Math.Min(100L, Math.Round((sent * 100.0) / total));
            else
                pct = jobs.All(j => j.State == QueueJobState.Completed) ? 100 : 0;

            double maxEtaSec = 0.0;
            foreach (TransferJob j in jobs.Where(j => j.State == QueueJobState.Running && j.EstimatedRemaining.HasValue))
            {
                double sec = j.EstimatedRemaining.Value.TotalSeconds;
                if (sec > maxEtaSec)
                    maxEtaSec = sec;
            }

            if (anyActive)
            {
                string eta = maxEtaSec > 0.1 ? FormatEtaSeconds(maxEtaSec) : "calculando...";
                UpdateActionProgressBar(pct, eta, "Enviando archivos...");
            }
            else if (pct >= 100)
            {
                RunFireAndForget(CompleteAndResetProgressAsync("Envío completado"), "CompleteAndResetProgress(Send)");
            }
        }

        private void RefreshActivityBadge(bool showToastForNew)
        {
            int unseen = TransferHistoryStore.GetUnseenReceivedCount();
            List<NotificationRecord> unread = NotificationCenterStore.GetAll(onlyUnread: true);
            _hasUnreadNotifications = unread.Count > 0;
            _pnlBellBtn.Invalidate();

            if (showToastForNew && unread.Count > 0)
            {
                NotificationRecord latest = unread[0];
                if (latest != null && !string.Equals(latest.Id, _lastShownNotificationId, StringComparison.Ordinal))
                {
                    _lastShownNotificationId = latest.Id;
                    NotificationPreferences prefs = NotificationCenterStore.LoadPreferences();
                    if (IsCategoryEnabled(prefs, latest.Category))
                    {
                        if (!WindowsToastNotifier.TryShow(latest))
                        {
                            var toast = new VisualToastForm(latest, prefs.ToastDurationSeconds, () => OpenActivityWindow("Todo"));
                            toast.Show();
                        }
                    }
                }
            }

            if (unseen != _lastSeenUnseenCount)
            {
                _lastSeenUnseenCount = unseen;
                if (unseen > 0)
                {
                    _btnNewReceivedChip.Text = $"↓ {unseen} nuevos";
                    _btnNewReceivedChip.Visible = true;
                }
                else
                {
                    _btnNewReceivedChip.Visible = false;
                }
                LayoutChromeControls();
            }
        }

        private static bool IsCategoryEnabled(NotificationPreferences prefs, NotificationCategory category)
        {
            if (prefs == null) return true;
            switch (category)
            {
                case NotificationCategory.Sent: return prefs.EnableSent;
                case NotificationCategory.Received: return prefs.EnableReceived;
                case NotificationCategory.Error: return prefs.EnableErrors;
                case NotificationCategory.AuthorizationRequest: return prefs.EnableAuthorization;
                default: return true;
            }
        }

        private void OnDiscoveryPeersUpdated()
        {
            if (IsDisposed || Disposing)
                return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(RefreshPeersAndAreas)); }
                catch (ObjectDisposedException) { }
                return;
            }
            RefreshPeersAndAreas();
        }

        private void OnQueueChanged()
        {
            if (IsDisposed || Disposing)
                return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(OnQueueChangedUi)); }
                catch (ObjectDisposedException) { }
                return;
            }
            OnQueueChangedUi();
        }

        private void OnQueueChangedUi()
        {
            bool hasQueueItems = _queue.GetSnapshot().Count > 0;
            if (_lnkEmptyViewQueue != null)
                _lnkEmptyViewQueue.Visible = hasQueueItems;
            if (_lnkFilesViewQueue != null)
                _lnkFilesViewQueue.Visible = hasQueueItems;

            if (_isSendingMode)
            {
                SyncQueueCards(forceRebuild: false);
                SyncSendProgressFromQueue();
            }
            UpdateSendPillAppearance();
        }

        private void OnQueueBatchCompleted(IReadOnlyList<TransferJob> snapshot)
        {
            if (IsDisposed || Disposing || snapshot == null || snapshot.Count == 0)
                return;

            int ok = snapshot.Count(j => j.State == QueueJobState.Completed);
            int fail = snapshot.Count(j => j.State == QueueJobState.Failed || j.State == QueueJobState.Cancelled || j.State == QueueJobState.WaitingApproval);

            NotificationCenterStore.PublishGrouped(
                fail > 0 ? NotificationCategory.Error : NotificationCategory.Sent,
                "batch-summary",
                fail > 0 ? "Envío con pendientes" : "Envío completado",
                $"{ok} enviados · {fail} pendientes",
                string.Empty);

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(async () =>
                    {
                        SyncQueueCards(forceRebuild: true);
                        UpdateSendPillAppearance();
                        RefreshActivityBadge(showToastForNew: true);
                        await CompleteAndResetProgressAsync(fail > 0 ? "Envío finalizado con pendientes" : "Envío completado");
                    }));
                }
                catch (ObjectDisposedException) { }
            }
            else
            {
                SyncQueueCards(forceRebuild: true);
                UpdateSendPillAppearance();
                RefreshActivityBadge(showToastForNew: true);
                RunFireAndForget(CompleteAndResetProgressAsync(fail > 0 ? "Envío finalizado con pendientes" : "Envío completado"), "CompleteAndResetProgress(Batch)");
            }
        }

        private void SyncVisualState()
        {
            bool hasQueueItems = _queue.GetSnapshot().Count > 0;
            if (_lnkEmptyViewQueue != null)
                _lnkEmptyViewQueue.Visible = hasQueueItems;
            if (_lnkFilesViewQueue != null)
                _lnkFilesViewQueue.Visible = hasQueueItems;

            if (_isSendingMode)
            {
                _pnlEmptyState.Visible = false;
                _pnlFilesStep.Visible = false;
                _pnlRecipientsStep.Visible = false;
                _pnlSendingState.Visible = true;
                SyncQueueCards(forceRebuild: true);
            }
            else if (_selectedPaths.Count == 0)
            {
                _isRecipientStep = false;
                _pnlEmptyState.Visible = true;
                _pnlFilesStep.Visible = false;
                _pnlRecipientsStep.Visible = false;
                _pnlSendingState.Visible = false;
                LayoutDropZoneControls();
            }
            else if (!_isRecipientStep)
            {
                _pnlEmptyState.Visible = false;
                _pnlFilesStep.Visible = true;
                _pnlRecipientsStep.Visible = false;
                _pnlSendingState.Visible = false;
                RebuildFileCards();
            }
            else
            {
                _pnlEmptyState.Visible = false;
                _pnlFilesStep.Visible = false;
                _pnlRecipientsStep.Visible = true;
                _pnlSendingState.Visible = false;
                _lblBatchSummary.Text = $"{_selectedPaths.Count} {(_selectedPaths.Count == 1 ? "archivo/carpeta" : "archivos/carpetas")} · {FormatBytes(_cachedSelectionBytes)}";
                RebuildAreaChips();
                RebuildPeerCards();
            }

            SyncBackButtonVisibility();
            UpdateSendPillAppearance();
        }

        private void ExitSendingViewToNewSend()
        {
            _isSendingMode = false;
            _isRecipientStep = false;
            _isResettingProgress = false;
            _batchAlreadyReset = false;
            UpdateActionProgressBar(0, string.Empty, "Listo");
            SyncVisualState();
        }

        private void EnterSendingView()
        {
            _isSendingMode = true;
            SyncVisualState();
            SyncSendProgressFromQueue();
        }

        private void UpdateSendPillAppearance()
        {
            if (_isSendingMode)
            {
                List<TransferJob> jobs = _queue.GetSnapshot();
                long total = jobs.Sum(j => Math.Max(0L, j.TotalBytes));
                long sent = jobs.Sum(j => Math.Max(0L, j.SentBytes));
                int pct = total > 0
                    ? (int)Math.Min(100, Math.Round((sent * 100.0) / total))
                    : (jobs.Count > 0 && jobs.All(j => j.State == QueueJobState.Completed) ? 100 : 0);

                bool anyActive = jobs.Any(j => j.State == QueueJobState.Running || j.State == QueueJobState.Queued || j.State == QueueJobState.Paused);
                _btnSendPill.Enabled = anyActive;
                _btnSendPill.Text = anyActive ? $"Enviando... {pct}%" : $"Listo {pct}%";
                return;
            }

            if (_selectedPaths.Count == 0 || _isLoadingFiles)
            {
                _btnSendPill.Enabled = false;
                _btnSendPill.Text = UiResources.SendBaseText;
                return;
            }

            if (!_isRecipientStep)
            {
                _btnSendPill.Enabled = true;
                _btnSendPill.Text = $"Para quién ({_selectedPaths.Count}) →";
                return;
            }

            int peers = _selectedPeerKeys.Count;
            _btnSendPill.Enabled = peers > 0;
            _btnSendPill.Text = peers > 0
                ? $"Enviar {_selectedPaths.Count} → {peers}"
                : "Elige destinatario";
        }

        private void RebuildFileCards()
        {
            Panel content = _scrollFiles.ContentPanel;
            content.BackColor = _palette.WindowBg;
            content.SuspendLayout();
            DisposeAndClearControls(content);

            int cardWidth = Math.Max(220, _scrollFiles.ClientSize.Width - 14);
            int cardHeight = 56;
            int gap = 8;

            for (int i = 0; i < _selectedPaths.Count; i++)
            {
                int idx = i;
                string path = _selectedPaths[idx];
                bool isHovered = (_hoveredFileIndex == idx);
                Color fillCol = isHovered ? _palette.ElevatedSurfaceBg : _palette.SurfaceBg;

                var card = new DoubleBufferedPanel
                {
                    Width = cardWidth,
                    Height = cardHeight,
                    Location = new Point(2, i * (cardHeight + gap)),
                    BackColor = _palette.WindowBg,
                    Cursor = Cursors.Default
                };

                var checkItem = new CheckBox
                {
                    Size = new Size(20, 22), Location = new Point(10, 17),
                    BackColor = Color.Transparent, ForeColor = _palette.AccentStart,
                    Checked = _checkedFilePaths.Contains(path), TabStop = true
                };
                checkItem.CheckedChanged += (s, e) =>
                {
                    if (_updatingFileSelection) return;
                    if (checkItem.Checked) _checkedFilePaths.Add(path);
                    else _checkedFilePaths.Remove(path);
                    UpdateFileSelectionControls();
                };
                card.Controls.Add(checkItem);

                var btnRemove = new DoubleBufferedPanel
                {
                    Size = new Size(28, 28),
                    Location = new Point(card.Width - 36, 14),
                    Visible = isHovered,
                    BackColor = fillCol,
                    Cursor = Cursors.Hand,
                    TabStop = true
                };
                btnRemove.Paint += (s, e) =>
                {
                    bool curRowHover = (_hoveredFileIndex == idx);
                    Color curCardFill = curRowHover ? _palette.ElevatedSurfaceBg : _palette.SurfaceBg;
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(curCardFill))
                        e.Graphics.FillRectangle(b, btnRemove.ClientRectangle);

                    if (curRowHover)
                    {
                        var circle = new RectangleF(2F, 2F, 24F, 24F);
                        using (var hoverCircleBrush = new SolidBrush(_palette.HoverSurfaceBg))
                            e.Graphics.FillEllipse(hoverCircleBrush, circle);
                    }

                    LineIcons.DrawIcon(e.Graphics, LineIconKind.Close, new Rectangle(7, 7, 14, 14), _palette.TextPrimary, 1.7F);
                };
                btnRemove.Click += (s, e) => RemovePathAt(idx);
                card.Controls.Add(btnRemove);

                Action<bool> setHover = hovered =>
                {
                    int targetIdx = hovered ? idx : -1;
                    if (_hoveredFileIndex == targetIdx && btnRemove.Visible == hovered)
                        return;
                    _hoveredFileIndex = targetIdx;
                    btnRemove.Visible = hovered;
                    btnRemove.Invalidate();
                    card.Invalidate();
                };

                card.MouseEnter += (s, e) => setHover(true);
                btnRemove.MouseEnter += (s, e) => setHover(true);
                card.MouseLeave += (s, e) =>
                {
                    Point pt = card.PointToClient(Cursor.Position);
                    if (!card.ClientRectangle.Contains(pt))
                        setHover(false);
                };

                card.Paint += (s, e) =>
                {
                    bool rowHov = (_hoveredFileIndex == idx);
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var winBrush = new SolidBrush(_palette.WindowBg))
                        e.Graphics.FillRectangle(winBrush, card.ClientRectangle);

                    Color currentFill = rowHov ? _palette.ElevatedSurfaceBg : _palette.SurfaceBg;
                    var r = new RectangleF(0.5F, 0.5F, card.Width - 1F, card.Height - 1F);
                    using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 12F))
                    using (var b = new SolidBrush(currentFill))
                    using (var p = new Pen(rowHov ? _palette.AccentStart : _palette.BorderSoft, 1F))
                    {
                        e.Graphics.FillPath(b, gp);
                        e.Graphics.DrawPath(p, gp);
                    }

                    Bitmap nativeIcon = GetNativeShellIconBitmap(path);
                    if (nativeIcon != null)
                    {
                        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        e.Graphics.DrawImage(nativeIcon, new Rectangle(37, 17, 22, 22));
                    }
                    else
                    {
                        LineIconKind kind = LineIcons.DetectFileKind(path);
                        Color iconCol = kind == LineIconKind.Folder ? _palette.StatusWarning : _palette.AccentStart;
                        LineIcons.DrawIcon(e.Graphics, kind, new Rectangle(36, 16, 24, 24), iconCol, 1.7F);
                    }

                    string name = Path.GetFileName(path);
                    if (string.IsNullOrEmpty(name)) name = path;

                    TextRenderer.DrawText(
                        e.Graphics,
                        name,
                        ThemeManager.BodyFont,
                        new Rectangle(68, 9, card.Width - 112, 21),
                        _palette.TextPrimary,
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

                    string sub = Directory.Exists(path) ? "Carpeta" : FormatBytes(SafeFileLength(path));
                    TextRenderer.DrawText(
                        e.Graphics,
                        sub,
                        ThemeManager.SecondaryFont,
                        new Rectangle(68, 30, card.Width - 112, 18),
                        _palette.TextSecondary,
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                };

                content.Controls.Add(card);
            }

            content.Height = _selectedPaths.Count > 0 ? (_selectedPaths.Count * (cardHeight + gap)) - gap + 4 : 10;
            content.ResumeLayout();
            _scrollFiles.AttachWheelRecursive(content);
            _scrollFiles.SyncLayout();

            _lblFilesSummary.Text = _selectedPaths.Count > 0
                ? $"{_selectedPaths.Count} {(_selectedPaths.Count == 1 ? "elemento" : "elementos")} · {FormatBytes(_cachedSelectionBytes)}"
                : string.Empty;
            UpdateFileSelectionControls();
        }

        private void RebuildAreaChips()
        {
            _pnlAreaChips.SuspendLayout();
            DisposeAndClearControls(_pnlAreaChips);

            var areas = new List<string> { "Todos" };
            foreach (PeerInfo peer in _cachedPeers)
            {
                if (peer == null || string.IsNullOrWhiteSpace(peer.Area))
                    continue;

                string areaName = peer.Area.Trim();
                if (!areas.Any(a => string.Equals(a, areaName, StringComparison.OrdinalIgnoreCase)))
                    areas.Add(areaName);
            }

            if (!string.Equals(_activeAreaFilter, "Todos", StringComparison.OrdinalIgnoreCase) &&
                !areas.Any(a => string.Equals(a, _activeAreaFilter, StringComparison.OrdinalIgnoreCase)))
            {
                _activeAreaFilter = "Todos";
            }

            foreach (string area in areas)
            {
                bool active = string.Equals(_activeAreaFilter, area, StringComparison.OrdinalIgnoreCase);
                int chipW = Math.Max(54, Math.Min(138, TextRenderer.MeasureText(area, ThemeManager.SecondaryFont).Width + 20));
                var chip = new Button
                {
                    Text = area,
                    Height = 28,
                    Width = chipW,
                    Margin = new Padding(0, 2, 6, 4),
                    TabStop = true
                };
                ThemeManager.ConfigureSmoothButton(chip, _palette, active ? ButtonVariant.Primary : ButtonVariant.Secondary, 14);
                string captured = area;
                chip.Click += (s, e) =>
                {
                    _activeAreaFilter = captured;
                    if (string.Equals(captured, "Todos", StringComparison.OrdinalIgnoreCase))
                    {
                        List<string> onlineKeys = _cachedPeers
                            .Where(IsPeerOnline)
                            .Select(PeerContactsStore.BuildContactKey)
                            .Where(k => !string.IsNullOrEmpty(k))
                            .ToList();

                        if (onlineKeys.Count > 0 && onlineKeys.All(k => _selectedPeerKeys.Contains(k)))
                        {
                            foreach (string k in onlineKeys)
                                _selectedPeerKeys.Remove(k);
                        }
                        else
                        {
                            foreach (string k in onlineKeys)
                                _selectedPeerKeys.Add(k);
                        }
                    }
                    RebuildAreaChips();
                    RebuildPeerCards();
                    UpdateSendPillAppearance();
                };
                _pnlAreaChips.Controls.Add(chip);
            }

            var plusChip = new Button
            {
                Text = UiResources.AddManualPeerChip,
                Size = new Size(30, 28),
                Margin = new Padding(0, 2, 0, 4),
                TabStop = true
            };
            ThemeManager.ConfigureSmoothButton(plusChip, _palette, ButtonVariant.Secondary, 14);
            plusChip.Click += (s, e) => AddManualPeer();
            _pnlAreaChips.Controls.Add(plusChip);

            _pnlAreaChips.ResumeLayout();
        }

        private void RefreshPeersAndAreas()
        {
            _cachedPeers = LoadDeduplicatedPeers();
            if (!_isSendingMode && _isRecipientStep && _selectedPaths.Count > 0)
            {
                RebuildAreaChips();
                RebuildPeerCards();
            }
        }

        private void RebuildPeerCards()
        {
            Panel content = _scrollPeers.ContentPanel;
            content.BackColor = _palette.WindowBg;
            content.SuspendLayout();
            DisposeAndClearControls(content);

            string query = (_txtPeerSearch.Text ?? string.Empty).Trim();
            bool hasFilterOrQuery = !string.Equals(_activeAreaFilter, "Todos", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(query);

            List<PeerInfo> peers = _cachedPeers
                .Where(p => string.Equals(_activeAreaFilter, "Todos", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Area, _activeAreaFilter, StringComparison.OrdinalIgnoreCase))
                .Where(p => string.IsNullOrEmpty(query) ||
                            (!string.IsNullOrEmpty(p.FullName) && p.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (!string.IsNullOrEmpty(p.Area) && p.Area.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (!string.IsNullOrEmpty(p.IPv4) && p.IPv4.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();

            int cardWidth = Math.Max(220, _scrollPeers.ClientSize.Width - 14);
            int cardHeight = 56;
            int gap = 8;

            if (peers.Count == 0)
            {
                var emptyCard = new DoubleBufferedPanel
                {
                    Width = cardWidth,
                    Height = 56,
                    Location = new Point(2, 0),
                    BackColor = _palette.WindowBg,
                    Cursor = hasFilterOrQuery ? Cursors.Default : Cursors.Hand
                };
                if (!hasFilterOrQuery)
                    emptyCard.Click += (s, e) => AddManualPeer();

                string emptyText = hasFilterOrQuery
                    ? "No se encontraron personas con ese nombre o IP"
                    : "Sin equipos en red · Pulsa ＋ para agregar por nombre o IP";

                emptyCard.Paint += (s, e) =>
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var winBrush = new SolidBrush(_palette.WindowBg))
                        e.Graphics.FillRectangle(winBrush, emptyCard.ClientRectangle);

                    var r = new RectangleF(0.5F, 0.5F, emptyCard.Width - 1F, emptyCard.Height - 1F);
                    using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 12F))
                    using (var b = new SolidBrush(_palette.SurfaceBg))
                    using (var p = new Pen(_palette.BorderSoft, 1F))
                    {
                        e.Graphics.FillPath(b, gp);
                        e.Graphics.DrawPath(p, gp);
                    }
                    TextRenderer.DrawText(
                        e.Graphics,
                        emptyText,
                        ThemeManager.SecondaryFont,
                        new Rectangle(14, 0, emptyCard.Width - 28, emptyCard.Height),
                        _palette.TextSecondary,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                };
                content.Controls.Add(emptyCard);
                content.Height = 62;
                content.ResumeLayout();
                _scrollPeers.AttachWheelRecursive(content);
                _scrollPeers.SyncLayout();
                return;
            }

            for (int i = 0; i < peers.Count; i++)
            {
                PeerInfo peer = peers[i];
                string key = PeerContactsStore.BuildContactKey(peer);
                bool online = IsPeerOnline(peer);

                var card = new DoubleBufferedPanel
                {
                    Width = cardWidth,
                    Height = cardHeight,
                    Location = new Point(2, i * (cardHeight + gap)),
                    BackColor = _palette.WindowBg,
                    Cursor = Cursors.Hand,
                    TabStop = true
                };

                Action toggleSelection = () =>
                {
                    if (_selectedPeerKeys.Contains(key))
                        _selectedPeerKeys.Remove(key);
                    else
                        _selectedPeerKeys.Add(key);
                    card.Invalidate();
                    UpdateSendPillAppearance();
                };

                card.Click += (s, e) => toggleSelection();
                card.GotFocus += (s, e) => card.Invalidate();
                card.LostFocus += (s, e) => card.Invalidate();
                card.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
                    {
                        e.Handled = true;
                        toggleSelection();
                    }
                };

                card.Paint += (s, e) =>
                {
                    bool checkedState = _selectedPeerKeys.Contains(key);
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var winBrush = new SolidBrush(_palette.WindowBg))
                        e.Graphics.FillRectangle(winBrush, card.ClientRectangle);

                    Color fillCol = checkedState ? _palette.ElevatedSurfaceBg : _palette.SurfaceBg;
                    var r = new RectangleF(0.5F, 0.5F, card.Width - 1F, card.Height - 1F);
                    using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 12F))
                    using (var b = new SolidBrush(fillCol))
                    using (var p = new Pen((checkedState || card.Focused) ? _palette.AccentStart : _palette.BorderSoft, (checkedState || card.Focused) ? 1.5F : 1F))
                    {
                        e.Graphics.FillPath(b, gp);
                        e.Graphics.DrawPath(p, gp);
                    }

                    var avRect = new RectangleF(12, 12, 32, 32);
                    using (var avBrush = new SolidBrush(_palette.ElevatedSurfaceBg))
                    {
                        e.Graphics.FillEllipse(avBrush, avRect);
                    }
                    string initials = GetInitials(peer.FullName);
                    Size initSz = TextRenderer.MeasureText(e.Graphics, initials, ThemeManager.AvatarFont, Size.Empty, TextFormatFlags.NoPadding);
                    TextRenderer.DrawText(
                        e.Graphics,
                        initials,
                        ThemeManager.AvatarFont,
                        new Point((int)Math.Round(avRect.X + (avRect.Width - initSz.Width) / 2F), (int)Math.Round(avRect.Y + (avRect.Height - initSz.Height) / 2F)),
                        _palette.TextPrimary,
                        TextFormatFlags.NoPadding);

                    TextRenderer.DrawText(
                        e.Graphics,
                        peer.FullName ?? peer.IPv4,
                        ThemeManager.BodyFont,
                        new Rectangle(54, 9, card.Width - 96, 20),
                        _palette.TextPrimary,
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

                    using (var dotB = new SolidBrush(online ? _palette.StatusSuccess : _palette.TextSecondary))
                    {
                        e.Graphics.FillEllipse(dotB, 54, 35, 7, 7);
                    }
                    string stateLabel = online ? "En línea" : "Sin conexión";
                    string subPeer = $"{(string.IsNullOrWhiteSpace(peer.Area) ? "General" : peer.Area)} · {peer.IPv4} · {stateLabel}";
                    TextRenderer.DrawText(
                        e.Graphics,
                        subPeer,
                        ThemeManager.SecondaryFont,
                        new Rectangle(67, 30, card.Width - 110, 18),
                        _palette.TextSecondary,
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

                    if (checkedState)
                    {
                        var chkRect = new RectangleF(card.Width - 34, 18, 20, 20);
                        using (var chkBrush = new SolidBrush(_palette.AccentStart))
                        {
                            e.Graphics.FillEllipse(chkBrush, chkRect);
                        }
                        using (var pen = new Pen(Color.White, 1.8F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        {
                            e.Graphics.DrawLine(pen, card.Width - 28, 28, card.Width - 25, 31);
                            e.Graphics.DrawLine(pen, card.Width - 25, 31, card.Width - 19, 25);
                        }
                    }
                };

                content.Controls.Add(card);
            }

            content.Height = (peers.Count * (cardHeight + gap)) - gap + 4;
            content.ResumeLayout();
            _scrollPeers.AttachWheelRecursive(content);
            _scrollPeers.SyncLayout();
        }

        private void SyncQueueCards(bool forceRebuild)
        {
            List<TransferJob> jobs = _queue.GetSnapshot();
            var recipientGroups = jobs
                .GroupBy(j => !string.IsNullOrWhiteSpace(j.TargetIp) ? j.TargetIp : (j.TargetLabel ?? string.Empty), StringComparer.OrdinalIgnoreCase)
                .ToList();
            int uniqueFiles = jobs.Select(j => j.SourcePath).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            int completedRecipients = recipientGroups.Count(g => g.Any() && g.All(j => j.State == QueueJobState.Completed));
            _lblSendingProgressTitle.Text = $"{completedRecipients} de {recipientGroups.Count} equipos completados · {uniqueFiles} archivos por equipo";

            string sig = string.Join(";", jobs.Select(j => $"{BuildJobKey(j)}:{j.State}:{_expandedQueueErrors.ContainsKey(BuildJobKey(j))}"));
            Panel content = _scrollQueue.ContentPanel;
            content.BackColor = _palette.WindowBg;

            if (!forceRebuild && string.Equals(sig, _lastQueueSignature, StringComparison.Ordinal) &&
                content.Controls.Count == jobs.Count + recipientGroups.Count)
            {
                var currentJobs = jobs.ToDictionary(BuildJobKey, StringComparer.OrdinalIgnoreCase);
                foreach (Control control in content.Controls)
                {
                    if (control.Tag is QueueCardTag tag && currentJobs.TryGetValue(tag.Key, out TransferJob currentJob))
                    {
                        tag.Job = currentJob;
                        control.Invalidate();
                    }
                }
                return;
            }

            _lastQueueSignature = sig;
            content.SuspendLayout();
            DisposeAndClearControls(content);

            int cardWidth = Math.Max(220, _scrollQueue.ClientSize.Width - 14);
            int yPos = 2;
            int gap = 10;
            bool isDarkTheme = _palette.WindowBg.GetBrightness() < 0.35F;

            foreach (var recipientGroup in recipientGroups)
            {
                TransferJob firstForRecipient = recipientGroup.First();
                var recipientHeader = new Label
                {
                    Text = $"{firstForRecipient.TargetLabel} · {recipientGroup.Count()} archivos",
                    AutoSize = false,
                    Width = cardWidth,
                    Height = 22,
                    Location = new Point(4, yPos),
                    BackColor = Color.Transparent,
                    ForeColor = _palette.TextSecondary,
                    Font = ThemeManager.SecondaryFont,
                    TextAlign = ContentAlignment.MiddleLeft
                };
                content.Controls.Add(recipientHeader);
                yPos += 24;

                foreach (TransferJob job in recipientGroup)
                {
                TransferJob capturedJob = job;
                string jobKey = BuildJobKey(capturedJob);
                bool isFailed = capturedJob.State == QueueJobState.Failed || capturedJob.State == QueueJobState.WaitingApproval;
                bool isPaused = capturedJob.State == QueueJobState.Paused;
                bool isDone = capturedJob.State == QueueJobState.Completed;
                bool isRunning = capturedJob.State == QueueJobState.Running;
                bool isQueued = capturedJob.State == QueueJobState.Queued;
                bool showTechDetail = _expandedQueueErrors.ContainsKey(jobKey);

                int cardHeight = isFailed ? (showTechDetail ? 116 : 86) : ((isRunning || isPaused) ? 76 : 58);

                var card = new DoubleBufferedPanel
                {
                    Width = cardWidth,
                    Height = cardHeight,
                    Location = new Point(2, yPos),
                    BackColor = _palette.WindowBg
                };

                var tag = new QueueCardTag
                {
                    Job = capturedJob,
                    Key = jobKey
                };
                card.Tag = tag;

                if (isRunning || isPaused || isQueued)
                {
                    var btnPause = new Button
                    {
                        Text = string.Empty,
                        Size = new Size(28, 24),
                        Location = new Point(card.Width - 72, 12),
                        Visible = string.Equals(_hoveredQueueKey, jobKey, StringComparison.Ordinal),
                        TabStop = true
                    };
                    ThemeManager.ConfigureSmoothButton(btnPause, _palette, ButtonVariant.Secondary, 8);
                    btnPause.Paint += (s, e) =>
                    {
                        LineIcons.DrawIcon(e.Graphics, LineIconKind.PauseIcon, new Rectangle(7, 5, 14, 14), _palette.TextPrimary, 1.6F);
                    };
                    btnPause.Click += (s, e) =>
                    {
                        if (string.IsNullOrWhiteSpace(capturedJob.JobId))
                            return;

                        if (capturedJob.State == QueueJobState.Paused)
                            _queue.SetJobPaused(capturedJob.JobId, false);
                        else
                            _queue.SetJobPaused(capturedJob.JobId, true);
                    };

                    var btnCancel = new Button
                    {
                        Text = string.Empty,
                        Size = new Size(28, 24),
                        Location = new Point(card.Width - 40, 12),
                        Visible = string.Equals(_hoveredQueueKey, jobKey, StringComparison.Ordinal),
                        TabStop = true
                    };
                    ThemeManager.ConfigureSmoothButton(btnCancel, _palette, ButtonVariant.Secondary, 8);
                    btnCancel.Paint += (s, e) =>
                    {
                        LineIcons.DrawIcon(e.Graphics, LineIconKind.Close, new Rectangle(7, 5, 14, 14), _palette.TextPrimary, 1.6F);
                    };
                    btnCancel.Click += (s, e) =>
                    {
                        if (string.IsNullOrWhiteSpace(capturedJob.JobId))
                            return;

                        bool cancelOne = ShowDimmedDialog(() =>
                            ModernAlertDialog.CreateConfirm(
                                "Cancelar envío",
                                $"¿Deseas cancelar el envío de '{capturedJob.ItemName}' hacia {capturedJob.TargetLabel}?",
                                "Sí, cancelar",
                                "Continuar")) == DialogResult.OK;

                        if (cancelOne)
                            _queue.CancelJob(capturedJob.JobId);
                    };

                    tag.BtnPause = btnPause;
                    tag.BtnCancel = btnCancel;
                    card.Controls.AddRange(new Control[] { btnPause, btnCancel });

                    Action<bool> setRowHover = hovered =>
                    {
                        _hoveredQueueKey = hovered ? jobKey : string.Empty;
                        btnPause.Visible = hovered;
                        btnCancel.Visible = hovered;
                    };

                    card.MouseEnter += (s, e) => setRowHover(true);
                    btnPause.MouseEnter += (s, e) => setRowHover(true);
                    btnCancel.MouseEnter += (s, e) => setRowHover(true);
                    card.MouseLeave += (s, e) =>
                    {
                        if (!card.ClientRectangle.Contains(card.PointToClient(Cursor.Position)))
                            setRowHover(false);
                    };
                }

                if (isFailed || capturedJob.State == QueueJobState.Cancelled)
                {
                    var btnRetry = new Button
                    {
                        Text = "Reintentar",
                        Size = new Size(86, 26),
                        Location = new Point(card.Width - 100, 12),
                        TabStop = true
                    };
                    ThemeManager.ConfigureSmoothButton(btnRetry, _palette, ButtonVariant.Secondary, 8);
                    btnRetry.Click += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(capturedJob.JobId))
                            _queue.RetryJob(capturedJob.JobId);
                        else
                            _queue.RetryFailedJobs();
                    };

                    var lnkTech = new LinkLabel
                    {
                        Text = showTechDetail ? "ocultar detalle" : "ver detalle técnico",
                        Font = ThemeManager.SecondaryFont,
                        BackColor = Color.Transparent,
                        LinkColor = _palette.AccentStart,
                        ActiveLinkColor = _palette.AccentEnd,
                        VisitedLinkColor = _palette.AccentStart,
                        LinkBehavior = LinkBehavior.HoverUnderline,
                        Location = new Point(card.Width - 134, 56),
                        AutoSize = true
                    };
                    lnkTech.Click += (s, e) =>
                    {
                        if (_expandedQueueErrors.ContainsKey(jobKey))
                            _expandedQueueErrors.Remove(jobKey);
                        else
                            _expandedQueueErrors[jobKey] = capturedJob.ErrorMessage ?? string.Empty;
                        SyncQueueCards(forceRebuild: true);
                    };

                    tag.BtnRetry = btnRetry;
                    tag.LnkTech = lnkTech;
                    card.Controls.AddRange(new Control[] { btnRetry, lnkTech });
                }

                card.Paint += (s, e) =>
                {
                    var curTag = card.Tag as QueueCardTag;
                    TransferJob curJob = curTag != null && curTag.Job != null ? curTag.Job : capturedJob;
                    bool curApproval = curJob.State == QueueJobState.WaitingApproval;
                    bool curFailed = curJob.State == QueueJobState.Failed || curApproval;
                    bool curPaused = curJob.State == QueueJobState.Paused;
                    bool curDone = curJob.State == QueueJobState.Completed;
                    bool curRunning = curJob.State == QueueJobState.Running;
                    bool curTech = curTag != null && _expandedQueueErrors.ContainsKey(curTag.Key);

                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var winBrush = new SolidBrush(_palette.WindowBg))
                        e.Graphics.FillRectangle(winBrush, card.ClientRectangle);

                    Color drawBg = curFailed
                        ? (isDarkTheme ? Color.FromArgb(46, 24, 28) : Color.FromArgb(255, 244, 245))
                        : _palette.SurfaceBg;

                    var r = new RectangleF(0.5F, 0.5F, card.Width - 1F, card.Height - 1F);
                    using (GraphicsPath gp = ThemeManager.CreateRoundedRectangle(r, 12F))
                    using (var bg = new SolidBrush(drawBg))
                    using (var border = new Pen(curApproval ? _palette.StatusWarning : (curFailed ? _palette.StatusError : _palette.BorderSoft), 1F))
                    {
                        e.Graphics.FillPath(bg, gp);
                        e.Graphics.DrawPath(border, gp);
                    }

                    Bitmap nativeIcon = GetNativeShellIconBitmap(curJob.SourcePath);
                    if (nativeIcon != null)
                    {
                        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        e.Graphics.DrawImage(nativeIcon, new Rectangle(13, 15, 22, 22));
                    }
                    else
                    {
                        LineIconKind stIcon = curDone
                            ? LineIconKind.CheckCircle
                            : (curPaused ? LineIconKind.PauseIcon : (curFailed ? LineIconKind.ErrorCircle : LineIcons.DetectFileKind(curJob.ItemName)));
                        Color stColor = curDone
                            ? _palette.StatusSuccess
                            : ((curPaused || curApproval) ? _palette.StatusWarning : (curFailed ? _palette.StatusError : _palette.AccentStart));
                        LineIcons.DrawIcon(e.Graphics, stIcon, new Rectangle(12, 14, 22, 22), stColor, 1.7F);
                    }

                    int titleRightMargin = curFailed ? 114 : 96;
                    TextRenderer.DrawText(
                        e.Graphics,
                        curJob.ItemName ?? string.Empty,
                        ThemeManager.BodyFont,
                        new Rectangle(42, 8, Math.Max(60, card.Width - 42 - titleRightMargin), 20),
                        _palette.TextPrimary,
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

                    TextRenderer.DrawText(
                        e.Graphics,
                        curJob.TargetLabel ?? string.Empty,
                        ThemeManager.SecondaryFont,
                        new Rectangle(42, 27, Math.Max(60, card.Width - 42 - titleRightMargin), 18),
                        _palette.TextSecondary,
                        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

                    if (curDone)
                    {
                        TextRenderer.DrawText(
                            e.Graphics,
                            "Enviado",
                            ThemeManager.SecondaryFont,
                            new Rectangle(card.Width - 88, 16, 76, 20),
                            _palette.StatusSuccess,
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                    }
                    else if (curJob.State == QueueJobState.Queued)
                    {
                        TextRenderer.DrawText(
                            e.Graphics,
                            "En espera",
                            ThemeManager.SecondaryFont,
                            new Rectangle(card.Width - 88, 16, 76, 20),
                            _palette.TextSecondary,
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                    }
                    else if (curRunning || curPaused)
                    {
                        double pct = curJob.TotalBytes > 0 ? Math.Min(100.0, (curJob.SentBytes * 100.0) / curJob.TotalBytes) : 0.0;
                        int barY = 52;
                        int barW = card.Width - 24;
                        var track = new RectangleF(12, barY, barW, 4F);
                        using (GraphicsPath tPath = ThemeManager.CreateRoundedRectangle(track, 2F))
                        using (var tBrush = new SolidBrush(_palette.ElevatedSurfaceBg))
                        {
                            e.Graphics.FillPath(tBrush, tPath);
                        }

                        float fillW = (float)(barW * (pct / 100.0));
                        if (fillW > 2F)
                        {
                            var fillR = new RectangleF(12, barY, fillW, 4F);
                            using (GraphicsPath fPath = ThemeManager.CreateRoundedRectangle(fillR, 2F))
                            using (var fGrad = new LinearGradientBrush(fillR, _palette.AccentStart, _palette.AccentEnd, LinearGradientMode.Horizontal))
                            {
                                e.Graphics.FillPath(fGrad, fPath);
                            }
                        }

                        string speed = curJob.BytesPerSecond > 0 ? FormatBytes((long)curJob.BytesPerSecond) + "/s" : string.Empty;
                        string leftText = $"{(int)Math.Round(pct)}%{(string.IsNullOrEmpty(speed) ? string.Empty : " · " + speed)}";
                        string etaText = curJob.EstimatedRemaining.HasValue && curRunning
                            ? FormatEtaSeconds(curJob.EstimatedRemaining.Value.TotalSeconds)
                            : (curPaused ? "En pausa" : string.Empty);

                        TextRenderer.DrawText(
                            e.Graphics,
                            leftText,
                            ThemeManager.SecondaryFont,
                            new Rectangle(12, 57, 170, 16),
                            _palette.TextSecondary,
                            TextFormatFlags.Left);

                        TextRenderer.DrawText(
                            e.Graphics,
                            etaText,
                            ThemeManager.SecondaryFont,
                            new Rectangle(card.Width - 135, 57, 123, 16),
                            _palette.TextSecondary,
                            TextFormatFlags.Right);
                    }
                    else if (curFailed)
                    {
                        string friendly = string.IsNullOrWhiteSpace(curJob.ErrorMessage)
                            ? "No se pudo completar el envío."
                            : curJob.ErrorMessage;
                        if (!string.IsNullOrWhiteSpace(curJob.SuggestedAction))
                            friendly += " " + curJob.SuggestedAction;

                        int msgWidth = Math.Max(80, card.Width - 154);
                        TextRenderer.DrawText(
                            e.Graphics,
                            friendly,
                            ThemeManager.SecondaryFont,
                            new Rectangle(14, 55, msgWidth, 22),
                            curApproval ? _palette.StatusWarning : _palette.StatusError,
                            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

                        if (curTech)
                        {
                            TextRenderer.DrawText(
                                e.Graphics,
                                $"Detalle: {curJob.ErrorMessage}",
                                ThemeManager.SecondaryFont,
                                new Rectangle(14, 84, card.Width - 28, 24),
                                _palette.TextSecondary,
                                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                        }
                    }
                };

                content.Controls.Add(card);
                yPos += cardHeight + gap;
                }
            }

            content.Height = Math.Max(10, yPos);
            content.ResumeLayout();
            _scrollQueue.AttachWheelRecursive(content);
            _scrollQueue.SyncLayout();
        }

        private void AddManualPeer()
        {
            using (var dlg = new ManualPeerDialog())
            {
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.CreatedPeer != null)
                {
                    PeerInfo peer = dlg.CreatedPeer;
                    if (dlg.SaveToAddressBook)
                        AddressBookStore.UpsertContact(peer, peer.Area);

                    _discovery.UpsertPeer(peer.FullName, peer.Area, peer.IPv4, peer.MachineName, peer.FingerprintSha256);
                    _selectedPeerKeys.Add(PeerContactsStore.BuildContactKey(peer));
                    RefreshPeersAndAreas();
                    UpdateSendPillAppearance();
                }
            }
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            bool valid = e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effect = valid ? DragDropEffects.Copy : DragDropEffects.None;
            if (valid && !_isDragHovering)
            {
                _isDragHovering = true;
                _pnlDropZone.Invalidate();
            }
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private void OnDragLeave(object sender, EventArgs e)
        {
            _isDragHovering = false;
            _pnlDropZone.Invalidate();
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            _isDragHovering = false;
            _pnlDropZone.Invalidate();
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (dropped != null)
                    RunFireAndForget(AddPathsAsync(dropped), "AddPathsAsync(DragDrop)");
            }
        }

        private void PickFilesDialog()
        {
            using (var ofd = new OpenFileDialog
            {
                Multiselect = true,
                Title = "Seleccionar archivos",
                CheckFileExists = true,
                CheckPathExists = true
            })
            {
                if (ofd.ShowDialog(this) == DialogResult.OK && ofd.FileNames != null && ofd.FileNames.Length > 0)
                    RunFireAndForget(AddPathsAsync(ofd.FileNames), "AddPathsAsync(OpenFileDialog)");
            }
        }

        private void PickFolderDialog()
        {
            List<string> folders = SelectFolderPaths();
            if (folders.Count > 0)
                RunFireAndForget(AddPathsAsync(folders), "AddPathsAsync(FolderPicker)");
        }

        private List<string> SelectFolderPaths()
        {
            List<string> folders = ShowNativeMultiFolderDialog(Handle, "Seleccionar una o varias carpetas");
            if (folders != null && folders.Count > 0)
                return folders;

            using (var fbd = new FolderBrowserDialog { Description = "Seleccionar carpeta" })
            {
                if (fbd.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
                    return new List<string> { fbd.SelectedPath };
            }
            return new List<string>();
        }

        private void PickContentDialog()
        {
            using (var picker = new ContentPickerDialog(_palette, SelectFolderPaths))
            {
                if (picker.ShowDialog(this) == DialogResult.OK && picker.SelectedPaths.Count > 0)
                    RunFireAndForget(AddPathsAsync(picker.SelectedPaths), "AddPathsAsync(ContentPicker)");
            }
        }

        private void PaintAddContentButton(object sender, PaintEventArgs e)
        {
            Button button = sender as Button;
            if (button == null || button.IsDisposed) return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF bounds = new RectangleF(0.5F, 0.5F, button.Width - 1F, button.Height - 1F);
            Color fill = button.ClientRectangle.Contains(button.PointToClient(Cursor.Position))
                ? _palette.HoverSurfaceBg
                : _palette.SurfaceBg;

            using (GraphicsPath path = ThemeManager.CreateRoundedRectangle(bounds, 10F))
            using (var brush = new SolidBrush(fill))
            using (var border = new Pen(Color.FromArgb(145, _palette.AccentStart), 1F))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(border, path);
            }

            int iconY = (button.Height - 16) / 2;
            using (var pen = new Pen(_palette.AccentStart, 1.8F))
            {
                e.Graphics.DrawLine(pen, 17, iconY + 8, 33, iconY + 8);
                e.Graphics.DrawLine(pen, 25, iconY, 25, iconY + 16);
            }

            TextRenderer.DrawText(e.Graphics, button.Text, button.Font,
                new Rectangle(40, 0, Math.Max(80, button.Width - 48), button.Height),
                _palette.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        private static List<string> ShowNativeMultiFolderDialog(IntPtr owner, string title)
        {
            var selected = new List<string>();
            IFileOpenDialog dialog = null;
            IShellItemArray items = null;

            try
            {
                dialog = (IFileOpenDialog)new FileOpenDialogCoClass();
                dialog.SetTitle(title ?? "Seleccionar carpetas");

                FOS options;
                dialog.GetOptions(out options);
                options |= FOS.FOS_PICKFOLDERS | FOS.FOS_ALLOWMULTISELECT | FOS.FOS_FORCEFILESYSTEM | FOS.FOS_PATHMUSTEXIST;
                dialog.SetOptions(options);

                int hr = dialog.Show(owner);
                if (hr != 0)
                    return selected;

                dialog.GetResults(out items);
                if (items == null)
                    return selected;

                uint count = 0;
                items.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IShellItem item;
                    if (items.GetItemAt(i, out item) == 0 && item != null)
                    {
                        try
                        {
                            IntPtr pszPath;
                            if (item.GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out pszPath) == 0 && pszPath != IntPtr.Zero)
                            {
                                string path = Marshal.PtrToStringAuto(pszPath);
                                Marshal.FreeCoTaskMem(pszPath);
                                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                                    selected.Add(path);
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(item);
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (items != null)
                    Marshal.ReleaseComObject(items);
                if (dialog != null)
                    Marshal.ReleaseComObject(dialog);
            }

            return selected;
        }

        private async Task AddPathsAsync(IEnumerable<string> paths)
        {
            _isLoadingFiles = true;
            UpdateSendPillAppearance();
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                List<string> candidates = (paths ?? Enumerable.Empty<string>())
                    .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int added = 0;
                int totalCandidates = Math.Max(1, candidates.Count);

                UpdateActionProgressBar(5, "calculando...", $"Cargando {candidates.Count} {(candidates.Count == 1 ? "elemento" : "elementos")}...");

                for (int i = 0; i < candidates.Count; i++)
                {
                    string p = candidates[i];
                    if (!_selectedPaths.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                    {
                        _selectedPaths.Add(p);
                        added++;
                    }

                    int pct = (int)Math.Round(((i + 1) * 65.0) / totalCandidates);
                    double elapsed = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    double estTotal = (elapsed / Math.Max(1, i + 1)) * totalCandidates;
                    string eta = FormatEtaSeconds(Math.Max(0.0, estTotal - elapsed));
                    UpdateActionProgressBar(pct, eta, "Cargando archivos y carpetas...");
                }

                if (_isSendingMode && added > 0)
                {
                    _isSendingMode = false;
                    _isRecipientStep = false;
                    ModernAlertDialog.ShowInfo(
                        this,
                        "Archivos listos para nuevo envío",
                        $"Se agregaron {added} {(added == 1 ? "elemento" : "elementos")}. Selecciona los destinatarios para enviarlos (la cola anterior sigue en segundo plano).");
                }

                SyncVisualState();
                await RecalculateSelectionSizeAsync().ConfigureAwait(true);
                await CompleteAndResetProgressAsync("Elementos cargados").ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                UpdateActionProgressBar(0, string.Empty, "Listo");
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("UI.MainForm", $"Error al agregar rutas ({ex.Message}).");
                UpdateActionProgressBar(0, string.Empty, "Listo");
            }
            finally
            {
                _isLoadingFiles = false;
                UpdateSendPillAppearance();
            }
        }

        private void SetAllFileSelection(bool selected)
        {
            if (_updatingFileSelection) return;
            _updatingFileSelection = true;
            try
            {
                _checkedFilePaths.Clear();
                if (selected)
                    foreach (string path in _selectedPaths) _checkedFilePaths.Add(path);
                RebuildFileCards();
            }
            finally { _updatingFileSelection = false; }
            UpdateFileSelectionControls();
        }

        private void UpdateFileSelectionControls()
        {
            if (_chkSelectAllFiles == null || _btnRemoveSelectedFiles == null) return;
            int count = _checkedFilePaths.Count(path => _selectedPaths.Contains(path, StringComparer.OrdinalIgnoreCase));
            _btnRemoveSelectedFiles.Visible = count > 0;
            _btnRemoveSelectedFiles.Text = count == 1 ? "Quitar (1)" : "Quitar (" + count + ")";
            _chkSelectAllFiles.Enabled = _selectedPaths.Count > 0;
            _updatingFileSelection = true;
            _chkSelectAllFiles.Checked = _selectedPaths.Count > 0 && count == _selectedPaths.Count;
            _updatingFileSelection = false;
        }

        private void RemoveCheckedPaths()
        {
            if (_checkedFilePaths.Count == 0) return;
            foreach (string path in _checkedFilePaths.ToList())
            {
                PathSizeCache.Invalidate(path);
                _selectedPaths.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
            }
            _checkedFilePaths.Clear();
            _hoveredFileIndex = -1;
            SyncVisualState();
            RunFireAndForget(RecalculateSelectionSizeAsync(), "RecalculateSelectionSizeAsync(RemoveCheckedPaths)");
        }

        private void RemovePathAt(int index)
        {
            if (index < 0 || index >= _selectedPaths.Count)
                return;
            string p = _selectedPaths[index];
            PathSizeCache.Invalidate(p);
            _selectedPaths.RemoveAt(index);
            _checkedFilePaths.Remove(p);
            _hoveredFileIndex = -1;
            SyncVisualState();
            RunFireAndForget(RecalculateSelectionSizeAsync(), "RecalculateSelectionSizeAsync(RemovePathAt)");
        }

        private async Task RecalculateSelectionSizeAsync()
        {
            long total = 0L;
            List<string> snapshot = _selectedPaths.ToList();
            int totalItems = Math.Max(1, snapshot.Count);
            Stopwatch sw = Stopwatch.StartNew();

            for (int i = 0; i < snapshot.Count; i++)
            {
                string p = snapshot[i];
                PathSizeSummary summary = await PathSizeCache.GetOrComputeAsync(p, _uiCts.Token).ConfigureAwait(true);
                total += summary.TotalBytes;

                int pct = 65 + (int)Math.Round(((i + 1) * 35.0) / totalItems);
                double elapsed = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                double estTotal = (elapsed / Math.Max(1, i + 1)) * totalItems;
                string eta = FormatEtaSeconds(Math.Max(0.0, estTotal - elapsed));
                UpdateActionProgressBar(Math.Min(99, pct), eta, "Calculando tamaño...");
            }

            _cachedSelectionBytes = total;
            if (!IsDisposed && !Disposing && !_isSendingMode && _selectedPaths.Count > 0)
            {
                if (!_isRecipientStep)
                    RebuildFileCards();
                else
                    _lblBatchSummary.Text = $"{_selectedPaths.Count} {(_selectedPaths.Count == 1 ? "archivo/carpeta" : "archivos/carpetas")} · {FormatBytes(_cachedSelectionBytes)}";
            }
        }

        private DialogResult ShowDimmedDialog(Func<Form> dialogFactory)
        {
            Form dimOverlay = null;
            try
            {
                if (!IsDisposed && !Disposing && IsHandleCreated && Visible)
                {
                    Point screenOrigin = PointToScreen(Point.Empty);
                    dimOverlay = new Form
                    {
                        FormBorderStyle = FormBorderStyle.None,
                        ShowInTaskbar = false,
                        StartPosition = FormStartPosition.Manual,
                        Location = screenOrigin,
                        Size = ClientSize,
                        BackColor = Color.Black,
                        Opacity = 0.42,
                        // Must remain enabled when used as the owner of ShowDialog.
                        // ShowDialog will disable the owner automatically for the modal lifetime.
                        Enabled = true,
                        TopMost = false
                    };
                    dimOverlay.Show(this);
                }

                using (Form dlg = dialogFactory())
                {
                    if (dlg == null)
                        return DialogResult.Cancel;
                    return dlg.ShowDialog(dimOverlay ?? (IWin32Window)this);
                }
            }
            finally
            {
                if (dimOverlay != null && !dimOverlay.IsDisposed)
                {
                    dimOverlay.Close();
                    dimOverlay.Dispose();
                }

                if (!IsDisposed && !Disposing)
                {
                    BringToFront();
                    Activate();
                    Focus();
                }
            }
        }

        private async void BtnSendPill_Click(object sender, EventArgs e)
        {
            if (_isSendingMode)
            {
                bool cancelActive = ShowDimmedDialog(() =>
                    ModernAlertDialog.CreateConfirm(
                        "Cancelar envío",
                        "¿Deseas detener y cancelar los envíos que están en curso?",
                        "Sí, cancelar",
                        "Continuar")) == DialogResult.OK;

                if (cancelActive)
                {
                    _queue.CancelAllActive();
                    UpdateActionProgressBar(0, string.Empty, "Listo");
                    UpdateSendPillAppearance();
                }
                return;
            }

            if (_selectedPaths.Count == 0)
                return;

            if (!_isRecipientStep)
            {
                _isRecipientStep = true;
                SyncVisualState();
                return;
            }

            List<PeerInfo> targets = _cachedPeers
                .Where(p => _selectedPeerKeys.Contains(PeerContactsStore.BuildContactKey(p)))
                .ToList();

            if (targets.Count == 0)
                return;

            List<PeerInfo> offlineTargets = targets.Where(t => !IsPeerOnline(t)).ToList();
            if (offlineTargets.Count > 0)
            {
                string offlineNames = string.Join(", ", offlineTargets.Select(t => t.FullName ?? t.IPv4));
                bool sendAnyway = ShowDimmedDialog(() =>
                    ModernAlertDialog.CreateConfirm(
                        "Destinatario sin conexión",
                        $"Aparecen sin conexión: {offlineNames}.\n\n¿Deseas enviar de todas formas o quitarlos de este envío?",
                        "Enviar igual",
                        "Quitar equipo")) == DialogResult.OK;

                if (!sendAnyway)
                {
                    foreach (PeerInfo off in offlineTargets)
                        _selectedPeerKeys.Remove(PeerContactsStore.BuildContactKey(off));

                    targets = targets.Where(IsPeerOnline).ToList();
                    RebuildPeerCards();
                    UpdateSendPillAppearance();
                    if (targets.Count == 0)
                        return;
                }
            }

            string recipientNames = string.Join(", ", targets.Select(t => $"{(t.FullName ?? t.IPv4)} ({t.IPv4})"));
            bool confirmedSend = ShowDimmedDialog(() =>
                ModernAlertDialog.CreateConfirm(
                    "Confirmar destinatarios",
                    $"Vas a enviar {_selectedPaths.Count} {(_selectedPaths.Count == 1 ? "elemento" : "elementos")} ({FormatBytes(_cachedSelectionBytes)}) a:\n\n{recipientNames}\n\n¿Confirmas el envío?\n",
                    "Enviar ahora",
                    "Cancelar")) == DialogResult.OK;

            if (!confirmedSend)
                return;

            List<string> itemsToSend = _selectedPaths.ToList();
            int fileCount = itemsToSend.Count;
            int peerCount = targets.Count;

            _isResettingProgress = false;
            _batchAlreadyReset = false;
            UpdateActionProgressBar(1, "preparando...", "Preparando envío...");

            try
            {
                await Task.Run(() => _queue.EnqueueBatch(itemsToSend, targets)).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                UpdateActionProgressBar(0, string.Empty, "Listo");
                ModernAlertDialog.ShowError(this, "No se pudo iniciar el envío", ex.Message);
                return;
            }

            _selectedPaths.Clear();
            _selectedPeerKeys.Clear();
            _cachedSelectionBytes = 0L;
            _isRecipientStep = false;
            _isSendingMode = true;
            _lastQueueSignature = string.Empty;
            _lblSendSummary.Text = $"{fileCount} {(fileCount == 1 ? "archivo" : "archivos")} → {peerCount} {(peerCount == 1 ? "equipo" : "equipos")}";

            SyncVisualState();
            SyncSendProgressFromQueue();
        }

        public void BringToFrontFromSecondInstance()
        {
            if (IsDisposed) return;
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Show();
            BringToFront();
            Activate();
        }

        private string BuildUserSubtitle()
        {
            string name = _localProfile != null ? _localProfile.FullName : string.Empty;
            string area = _localProfile != null ? _localProfile.Area : string.Empty;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(area))
                return $"{name} · {area}";
            return !string.IsNullOrWhiteSpace(name) ? name : area;
        }

        private void OpenActivityWindow(string initialTab)
        {
            using (var dlg = new ActivityForm(initialTab))
                dlg.ShowDialog(this);
            RefreshActivityBadge(showToastForNew: false);
        }

        private void OpenSettings()
        {
            using (var dlg = new SettingsForm())
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _palette = ThemeManager.GetCurrentPalette();
                    ApplyPaletteToMain();
                    RefreshActivityBadge(showToastForNew: false);
                }
            }
        }

        private void OpenProfileWizard()
        {
            using (var dlg = new FirstRunWizardForm())
            {
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.RegisteredProfile != null)
                {
                    _localProfile = dlg.RegisteredProfile;
                    _queue.SetLocalProfile(_localProfile);
                    _discovery.UpdateLocalProfile(_localProfile);
                    _lblUserArea.Text = BuildUserSubtitle();
                    _pnlAvatarBtn.Invalidate();
                }
            }
        }

        private void ApplyPaletteToMain()
        {
            BackColor = _palette.WindowBg;
            ForeColor = _palette.TextPrimary;
            _pnlHeader.BackColor = _palette.WindowBg;
            _pnlBackBtn.BackColor = _palette.WindowBg;
            _pnlThemeBtn.BackColor = _palette.WindowBg;
            _pnlBellBtn.BackColor = _palette.WindowBg;
            _pnlAvatarBtn.BackColor = _palette.WindowBg;
            if (_avatarMenu != null)
            {
                _avatarMenu.BackColor = _palette.SurfaceBg;
                _avatarMenu.ForeColor = _palette.TextPrimary;
                _avatarMenu.Renderer = new ModernAvatarMenuRenderer(_palette);
            }
            if (_trayMenu != null)
            {
                _trayMenu.BackColor = _palette.SurfaceBg;
                _trayMenu.ForeColor = _palette.TextPrimary;
                _trayMenu.Renderer = new ModernAvatarMenuRenderer(_palette);
            }
            _pnlActionProgress.BackColor = _palette.WindowBg;
            _pnlProgTop.BackColor = _palette.WindowBg;
            _pnlProgressTrack.BackColor = _palette.WindowBg;
            _lblProgressCaption.BackColor = Color.Transparent;
            _lblProgressCaption.ForeColor = _palette.TextSecondary;
            _lblProgressStats.BackColor = Color.Transparent;
            _lblProgressStats.ForeColor = _palette.AccentStart;
            _pnlEmptyState.BackColor = _palette.WindowBg;
            _pnlDropZone.BackColor = _palette.WindowBg;
            _lnkChooseFolder.BackColor = Color.Transparent;
            _lnkChooseFolder.LinkColor = _palette.AccentStart;
            _lnkEmptyViewQueue.BackColor = Color.Transparent;
            _lnkEmptyViewQueue.LinkColor = _palette.AccentStart;
            _pnlFilesStep.BackColor = _palette.WindowBg;
            _pnlTopFilesActions.BackColor = _palette.WindowBg;
            _pnlFilesHeader.BackColor = _palette.WindowBg;
            _spacerFilesBtn.BackColor = _palette.WindowBg;
            _lnkFilesViewQueue.BackColor = Color.Transparent;
            _lnkFilesViewQueue.LinkColor = _palette.AccentStart;
            _scrollFiles.BackColor = _palette.WindowBg;
            _pnlRecipientsStep.BackColor = _palette.WindowBg;
            _pnlBatchPill.BackColor = _palette.WindowBg;
            _lblBatchSummary.BackColor = Color.Transparent;
            _lblBatchSummary.ForeColor = _palette.TextPrimary;
            _lnkBackToFiles.BackColor = Color.Transparent;
            _lnkBackToFiles.LinkColor = _palette.AccentStart;
            _pnlAreaChips.BackColor = _palette.WindowBg;
            _scrollPeers.BackColor = _palette.WindowBg;
            _pnlSearchBox.BackColor = _palette.WindowBg;
            _txtPeerSearch.BackColor = _palette.SurfaceBg;
            _txtPeerSearch.ForeColor = _palette.TextPrimary;
            _lblSearchPlaceholder.BackColor = _palette.SurfaceBg;
            _lblSearchPlaceholder.ForeColor = _palette.TextSecondary;
            _pnlSendingState.BackColor = _palette.WindowBg;
            _pnlSendingHeader.BackColor = _palette.WindowBg;
            _scrollQueue.BackColor = _palette.WindowBg;
            _lblSendSummary.BackColor = Color.Transparent;
            _lnkEditBatch.BackColor = Color.Transparent;
            _lnkEditBatch.LinkColor = _palette.AccentStart;
            _pnlFooter.BackColor = _palette.WindowBg;
            _pnlFooterControlsRow.BackColor = _palette.WindowBg;
            _pnlLockBadge.BackColor = _palette.WindowBg;
            _pnlServiceDot.BackColor = _palette.WindowBg;
            _lblUserName.BackColor = Color.Transparent;
            _lblUserName.ForeColor = _palette.TextPrimary;
            _lblUserArea.BackColor = Color.Transparent;
            _lblUserArea.ForeColor = _palette.TextSecondary;
            _lblFilesSummary.BackColor = Color.Transparent;
            _lblFilesSummary.ForeColor = _palette.TextSecondary;
            if (_chkSelectAllFiles != null)
            {
                _chkSelectAllFiles.ForeColor = _palette.TextSecondary;
                _chkSelectAllFiles.BackColor = Color.Transparent;
            }
            if (_btnRemoveSelectedFiles != null)
                ThemeManager.ConfigureSmoothButton(_btnRemoveSelectedFiles, _palette, ButtonVariant.Danger, 8);
            _lblServiceStatus.BackColor = Color.Transparent;
            _lblServiceStatus.ForeColor = _palette.TextSecondary;

            ThemeManager.ConfigureSmoothButton(_btnAddMoreBar, _palette, ButtonVariant.Secondary, 10);
            ThemeManager.ConfigureSmoothButton(_btnNewReceivedChip, _palette, ButtonVariant.Secondary, 15);
            ThemeManager.ConfigureSmoothButton(_btnSendPill, _palette, ButtonVariant.Primary, 20);
            LayoutChromeControls();
            SyncVisualState();
            _pnlBackBtn.Invalidate();
            _pnlThemeBtn.Invalidate();
            _pnlBellBtn.Invalidate();
            _pnlAvatarBtn.Invalidate();
            _pnlActionProgress.Invalidate();
            _pnlProgressTrack.Invalidate();
            Invalidate(true);
        }

        private static bool IsServiceRunning()
        {
            try
            {
                using (var sc = new ServiceController("ONKOSTransferService"))
                    return sc.Status == ServiceControllerStatus.Running;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static long SafeFileLength(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0L;
            }
        }

        private static string GetInitials(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "OT";
            string[] parts = name.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1)
                return parts[0].Substring(0, Math.Min(2, parts[0].Length)).ToUpperInvariant();
            return (parts[0].Substring(0, 1) + parts[parts.Length - 1].Substring(0, 1)).ToUpperInvariant();
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024L) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024.0) return kb.ToString("0.#") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024.0) return mb.ToString("0.#") + " MB";
            return (mb / 1024.0).ToString("0.##") + " GB";
        }

        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_SMALLICON = 0x000000001;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [Flags]
        private enum FOS : uint
        {
            FOS_OVERWRITEPROMPT = 0x00000002,
            FOS_STRICTFILETYPES = 0x00000004,
            FOS_NOCHANGEDIR = 0x00000008,
            FOS_PICKFOLDERS = 0x00000020,
            FOS_FORCEFILESYSTEM = 0x00000040,
            FOS_ALLNONSTORAGEITEMS = 0x00000080,
            FOS_NOVALIDATE = 0x00000100,
            FOS_ALLOWMULTISELECT = 0x00000200,
            FOS_PATHMUSTEXIST = 0x00000800,
            FOS_FILEMUSTEXIST = 0x00001000,
            FOS_CREATEPROMPT = 0x00002000,
            FOS_SHAREAWARE = 0x00004000,
            FOS_NOREADONLYRETURN = 0x00008000,
            FOS_NOTESTFILECREATE = 0x00010000,
            FOS_HIDEMRUPLACES = 0x00020000,
            FOS_HIDEPINNEDPLACES = 0x00040000,
            FOS_NODEREFERENCELINKS = 0x00100000,
            FOS_OKBUTTONNEEDSINTERACTION = 0x00200000,
            FOS_DONTADDTORECENT = 0x02000000,
            FOS_FORCESHOWHIDDEN = 0x10000000
        }

        private enum SIGDN : uint
        {
            SIGDN_NORMALDISPLAY = 0x00000000,
            SIGDN_FILESYSPATH = 0x80058000
        }

        [ComImport]
        [Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogCoClass
        {
        }

        [ComImport]
        [Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show([In] IntPtr hwndOwner);
            void SetFileTypes([In] uint cFileTypes, [In] IntPtr rgFilterSpec);
            void SetFileTypeIndex([In] uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise([In] IntPtr pfde, out uint pdwCookie);
            void Unadvise([In] uint dwCookie);
            void SetOptions([In] FOS fos);
            void GetOptions(out FOS pfos);
            void SetDefaultFolder([In] IShellItem psi);
            void SetFolder([In] IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([In, MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([In, MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([In, MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([In, MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace([In] IShellItem psi, int fdcp);
            void SetDefaultExtension([In, MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close([In] int hr);
            void SetClientGuid([In] ref Guid guid);
            void ClearClientKeys();
            void SetFilter([In] IntPtr pFilter);
        }

        [ComImport]
        [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog : IFileDialog
        {
            [PreserveSig] new int Show([In] IntPtr hwndOwner);
            new void SetFileTypes([In] uint cFileTypes, [In] IntPtr rgFilterSpec);
            new void SetFileTypeIndex([In] uint iFileType);
            new void GetFileTypeIndex(out uint piFileType);
            new void Advise([In] IntPtr pfde, out uint pdwCookie);
            new void Unadvise([In] uint dwCookie);
            new void SetOptions([In] FOS fos);
            new void GetOptions(out FOS pfos);
            new void SetDefaultFolder([In] IShellItem psi);
            new void SetFolder([In] IShellItem psi);
            new void GetFolder(out IShellItem ppsi);
            new void GetCurrentSelection(out IShellItem ppsi);
            new void SetFileName([In, MarshalAs(UnmanagedType.LPWStr)] string pszName);
            new void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            new void SetTitle([In, MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            new void SetOkButtonLabel([In, MarshalAs(UnmanagedType.LPWStr)] string pszText);
            new void SetFileNameLabel([In, MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            new void GetResult(out IShellItem ppsi);
            new void AddPlace([In] IShellItem psi, int fdcp);
            new void SetDefaultExtension([In, MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            new void Close([In] int hr);
            new void SetClientGuid([In] ref Guid guid);
            new void ClearClientKeys();
            new void SetFilter([In] IntPtr pFilter);
            void GetResults(out IShellItemArray ppenum);
            void GetSelectedItems(out IShellItemArray ppsai);
        }

        [ComImport]
        [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler([In] IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName([In] SIGDN sigdnName, out IntPtr ppszName);
            void GetAttributes([In] uint sfgaoMask, out uint psfgaoAttribs);
            void Compare([In] IShellItem psi, [In] uint hint, out int piOrder);
        }

        [ComImport]
        [Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemArray
        {
            void BindToHandler([In] IntPtr pbc, [In] ref Guid rbhid, [In] ref Guid riid, out IntPtr ppvOut);
            void GetParent(out IShellItem ppsi);
            void GetAttributes([In] int AttribFlags, [In] uint sfgaoMask, out uint psfgaoAttribs);
            void GetCount(out uint pdwNumItems);
            [PreserveSig] int GetItemAt([In] uint dwIndex, out IShellItem ppsi);
            void EnumItems([Out] IntPtr ppenumShellItems);
        }
    }
}
