using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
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

        private readonly LanDiscoveryService _discovery = new LanDiscoveryService();
        private readonly TransferQueueManager _queue = new TransferQueueManager();
        private readonly CancellationTokenSource _uiCts = new CancellationTokenSource();
        private readonly System.Windows.Forms.Timer _liveSyncTimer;
        private readonly System.Windows.Forms.Timer _fadeTimer;
        private readonly NotifyIcon _trayIcon;
        private readonly ContextMenuStrip _trayMenu;
        private readonly ContextMenuStrip _avatarMenu;

        private PeerInfo _localProfile;
        private ThemePalette _palette;
        private long _cachedSelectionBytes;
        private int _lastSeenUnseenCount = -1;
        private string _lastShownNotificationId;
        private string _activeAreaFilter = "Todos";
        private bool _isSendingMode;
        private bool _isDragHovering;
        private int _hoveredFileIndex = -1;
        private string _hoveredQueueKey = string.Empty;

        private List<PeerInfo> _cachedPeers = new List<PeerInfo>();
        private readonly List<string> _selectedPaths = new List<string>();
        private readonly HashSet<string> _selectedPeerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _expandedQueueErrors = new Dictionary<string, string>(StringComparer.Ordinal);

        // Cabecera
        private readonly Panel _pnlHeader;
        private readonly Panel _pnlAvatarBtn;
        private readonly Panel _pnlBellBtn;
        private readonly Label _lblUserName;
        private readonly Label _lblUserArea;
        private bool _hasUnreadNotifications;

        // Estado 1: Vacío
        private readonly Panel _pnlEmptyState;
        private readonly DoubleBufferedPanel _pnlDropZone;
        private readonly LinkLabel _lnkChooseFolder;

        // Estado 2: Con archivos y destinatarios
        private readonly Panel _pnlComposeState;
        private readonly Button _btnAddMoreBar;
        private readonly Label _lblFilesSummary;
        private readonly DoubleBufferedPanel _pnlFilesList;
        private readonly FlowLayoutPanel _pnlAreaChips;
        private readonly TextBox _txtPeerSearch;
        private readonly DoubleBufferedPanel _pnlPeersList;

        // Estado 3: Enviando / Cola
        private readonly Panel _pnlSendingState;
        private readonly Label _lblSendSummary;
        private readonly LinkLabel _lnkEditBatch;
        private readonly Label _lblSendingProgressTitle;
        private readonly DoubleBufferedPanel _pnlQueueList;

        // Pie
        private readonly Panel _pnlFooter;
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

            Text = UiResources.AppTitle;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Size = new Size(460, 760);
            MinimumSize = new Size(410, 620);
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
                FileLogger.Instance.Warn("UI.MainForm", \$"No se pudo cargar icono ({ex.Message}).");
            }

            // Cabecera
            _pnlHeader = new DoubleBufferedPanel
            {
                Dock = DockStyle.Top,
                Height = 68,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 12, 18, 8)
            };
            _pnlHeader.Paint += OnHeaderPaint;

            _lblUserName = new Label
            {
                Text = UiResources.AppTitle,
                Font = ThemeManager.SectionFont,
                ForeColor = _palette.TextPrimary,
                Location = new Point(58, 10),
                AutoSize = true
            };

            _lblUserArea = new Label
            {
                Text = BuildUserSubtitle(),
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Location = new Point(58, 34),
                AutoSize = true
            };

            _avatarMenu = new ContextMenuStrip();
            _avatarMenu.Items.Add("Abrir recibidos", null, (s, e) => OpenInboxFolder());
            _avatarMenu.Items.Add("Mi perfil", null, (s, e) => OpenProfileWizard());
            _avatarMenu.Items.Add("Configuración", null, (s, e) => OpenSettings());
            _avatarMenu.Items.Add("Ayuda", null, (s, e) => ShowHelpDialog());

            _pnlAvatarBtn = new DoubleBufferedPanel
            {
                Size = new Size(34, 34),
                Location = new Point(Math.Max(120, ClientSize.Width - 52), 17),
                Cursor = Cursors.Hand
            };
            _pnlAvatarBtn.Paint += OnAvatarPaint;
            _pnlAvatarBtn.Click += (s, e) => _avatarMenu.Show(_pnlAvatarBtn, new Point(0, _pnlAvatarBtn.Height + 6));

            _pnlBellBtn = new DoubleBufferedPanel
            {
                Size = new Size(34, 34),
                Location = new Point(Math.Max(80, ClientSize.Width - 92), 17),
                Cursor = Cursors.Hand
            };
            _pnlBellBtn.Paint += OnBellPaint;
            _pnlBellBtn.Click += (s, e) => OpenActivityWindow("Alertas");

            _pnlHeader.Controls.AddRange(new Control[] { _lblUserName, _lblUserArea, _pnlBellBtn, _pnlAvatarBtn });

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
                BackColor = _palette.SurfaceBg,
                Cursor = Cursors.Hand
            };
            _pnlDropZone.Paint += OnDropZonePaint;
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
                BackColor = _palette.SurfaceBg
            };
            _lnkChooseFolder.Click += (s, e) => PickFolderDialog();
            _pnlDropZone.Controls.Add(_lnkChooseFolder);
            _pnlDropZone.Resize += (s, e) => LayoutDropZoneControls();
            _pnlEmptyState.Controls.Add(_pnlDropZone);

            // Estado 2: Con archivos y destinatarios
            _pnlComposeState = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 4, 18, 8),
                Visible = false
            };

            _btnAddMoreBar = new Button
            {
                Text = UiResources.AddMoreFilesText,
                Dock = DockStyle.Top,
                Height = 36
            };
            ThemeManager.ConfigureSmoothButton(_btnAddMoreBar, _palette, ButtonVariant.Secondary, 10);
            _btnAddMoreBar.Click += (s, e) => PickFilesDialog();

            var pnlFilesHeader = new Panel { Dock = DockStyle.Top, Height = 26, Padding = new Padding(0, 6, 0, 0) };
            var lblForSend = new Label
            {
                Text = "Para enviar",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Dock = DockStyle.Left,
                AutoSize = true
            };
            _lblFilesSummary = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            pnlFilesHeader.Controls.AddRange(new Control[] { lblForSend, _lblFilesSummary });

            _pnlFilesList = new DoubleBufferedPanel
            {
                Dock = DockStyle.Top,
                Height = 148,
                AutoScroll = true,
                BackColor = _palette.WindowBg
            };
            _pnlFilesList.Resize += (s, e) => RebuildFileCards();

            var lblSendTo = new Label
            {
                Text = "Enviar a",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Dock = DockStyle.Top,
                Height = 22,
                Padding = new Padding(0, 6, 0, 0)
            };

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

            _txtPeerSearch = new TextBox
            {
                Dock = DockStyle.Top,
                Height = 28,
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Visible = false
            };
            _txtPeerSearch.TextChanged += (s, e) => RebuildPeerCards();

            _pnlPeersList = new DoubleBufferedPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = _palette.WindowBg
            };
            _pnlPeersList.Resize += (s, e) => RebuildPeerCards();

            _pnlComposeState.Controls.Add(_pnlPeersList);
            _pnlComposeState.Controls.Add(_txtPeerSearch);
            _pnlComposeState.Controls.Add(_pnlAreaChips);
            _pnlComposeState.Controls.Add(lblSendTo);
            _pnlComposeState.Controls.Add(_pnlFilesList);
            _pnlComposeState.Controls.Add(pnlFilesHeader);
            _pnlComposeState.Controls.Add(_btnAddMoreBar);

            // Estado 3: Enviando / Cola
            _pnlSendingState = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 4, 18, 8),
                Visible = false
            };

            var pnlBatchBanner = new Panel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = _palette.ElevatedSurfaceBg,
                Padding = new Padding(12, 8, 12, 8)
            };
            _lblSendSummary = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextPrimary,
                Dock = DockStyle.Left,
                AutoSize = true
            };
            _lnkEditBatch = new LinkLabel
            {
                Text = "Editar",
                Font = ThemeManager.SecondaryFont,
                LinkColor = _palette.AccentStart,
                ActiveLinkColor = _palette.AccentEnd,
                VisitedLinkColor = _palette.AccentStart,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            _lnkEditBatch.Click += (s, e) => ExitSendingViewToEdit();
            pnlBatchBanner.Controls.AddRange(new Control[] { _lblSendSummary, _lnkEditBatch });

            var pnlSendingHeader = new Panel { Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0) };
            var lblSendingLabel = new Label
            {
                Text = "Enviando",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Dock = DockStyle.Left,
                AutoSize = true
            };
            _lblSendingProgressTitle = new Label
            {
                Text = string.Empty,
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Dock = DockStyle.Right,
                AutoSize = true
            };
            pnlSendingHeader.Controls.AddRange(new Control[] { lblSendingLabel, _lblSendingProgressTitle });

            _pnlQueueList = new DoubleBufferedPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = _palette.WindowBg
            };
            _pnlQueueList.Resize += (s, e) => RebuildQueueCards();

            _pnlSendingState.Controls.Add(_pnlQueueList);
            _pnlSendingState.Controls.Add(pnlSendingHeader);
            _pnlSendingState.Controls.Add(pnlBatchBanner);

            // Barra inferior
            _pnlFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 64,
                BackColor = _palette.WindowBg,
                Padding = new Padding(18, 10, 18, 12)
            };

            _pnlLockBadge = new DoubleBufferedPanel
            {
                Size = new Size(18, 18),
                Location = new Point(18, 22),
                Cursor = Cursors.Hand
            };
            _pnlLockBadge.Paint += (s, e) => LineIcons.DrawIcon(e.Graphics, LineIconKind.Lock, new Rectangle(1, 1, 16, 16), _palette.TextSecondary, 1.5F);
            var tip = new ToolTip();
            tip.SetToolTip(_pnlLockBadge, "Conexión cifrada");

            _pnlServiceDot = new DoubleBufferedPanel
            {
                Size = new Size(8, 8),
                Location = new Point(42, 27)
            };
            _pnlServiceDot.Paint += OnServiceDotPaint;

            _lblServiceStatus = new Label
            {
                Text = "Servicio activo",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                Location = new Point(54, 22),
                AutoSize = true
            };

            _btnNewReceivedChip = new Button
            {
                Text = string.Empty,
                Size = new Size(88, 30),
                Location = new Point(140, 17),
                Visible = false
            };
            ThemeManager.ConfigureSmoothButton(_btnNewReceivedChip, _palette, ButtonVariant.Secondary, 15);
            _btnNewReceivedChip.Click += (s, e) => OpenActivityWindow("Recibidos");

            _btnSendPill = new Button
            {
                Text = UiResources.SendBaseText,
                Size = new Size(188, 40),
                Location = new Point(Math.Max(234, ClientSize.Width - 206), 12),
                Enabled = false
            };
            ThemeManager.ConfigureSmoothButton(_btnSendPill, _palette, ButtonVariant.Primary, 20);
            _btnSendPill.Click += BtnSendPill_Click;

            _pnlFooter.Controls.AddRange(new Control[]
            {
                _pnlLockBadge,
                _pnlServiceDot,
                _lblServiceStatus,
                _btnNewReceivedChip,
                _btnSendPill
            });

            // Bandeja del sistema
            _trayMenu = new ContextMenuStrip();
