using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ONKOS.UI
{
    /// <summary>
    /// Permite preparar una sola selección combinada de archivos y carpetas.
    /// </summary>
    public sealed class ContentPickerDialog : Form
    {
        private readonly ThemePalette _palette;
        private readonly Func<List<string>> _selectFolders;
        private readonly ListBox _items;
        private readonly Label _summary;
        private readonly List<string> _selected = new List<string>();

        public IList<string> SelectedPaths => _selected.AsReadOnly();

        public ContentPickerDialog(ThemePalette palette, Func<List<string>> selectFolders)
        {
            _palette = palette ?? ThemeManager.GetCurrentPalette();
            _selectFolders = selectFolders;

            Text = "Agregar contenido";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(520, 420);
            MinimumSize = new Size(480, 380);
            BackColor = _palette.WindowBg;
            ForeColor = _palette.TextPrimary;
            Font = ThemeManager.BodyFont;

            var title = new Label
            {
                Text = "Prepara los elementos que vas a enviar",
                Font = ThemeManager.SectionFont,
                ForeColor = _palette.TextPrimary,
                AutoSize = true,
                Location = new Point(18, 16)
            };
            var subtitle = new Label
            {
                Text = "Puedes combinar archivos y carpetas antes de continuar.",
                Font = ThemeManager.SecondaryFont,
                ForeColor = _palette.TextSecondary,
                AutoSize = true,
                Location = new Point(18, 43)
            };

            var addFiles = new Button { Text = "+ Archivos", Size = new Size(116, 34), Location = new Point(18, 76) };
            ThemeManager.ConfigureSmoothButton(addFiles, _palette, ButtonVariant.Secondary, 9);
            addFiles.Click += (s, e) => AddFiles();

            var addFolders = new Button { Text = "+ Carpetas", Size = new Size(116, 34), Location = new Point(142, 76) };
            ThemeManager.ConfigureSmoothButton(addFolders, _palette, ButtonVariant.Secondary, 9);
            addFolders.Click += (s, e) => AddFolders();

            var remove = new Button { Text = "Quitar", Size = new Size(82, 34), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            remove.Location = new Point(ClientSize.Width - 100, 76);
            ThemeManager.ConfigureSmoothButton(remove, _palette, ButtonVariant.Secondary, 9);
            remove.Click += (s, e) => RemoveSelected();

            _items = new ListBox
            {
                Location = new Point(18, 120),
                Size = new Size(ClientSize.Width - 36, 224),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = _palette.SurfaceBg,
                ForeColor = _palette.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false,
                Font = ThemeManager.SecondaryFont
            };

            _summary = new Label
            {
                Text = "Aún no has agregado elementos.",
                Location = new Point(18, 352),
                Size = new Size(260, 22),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
                ForeColor = _palette.TextSecondary,
                Font = ThemeManager.SecondaryFont
            };

            var cancel = new Button { Text = "Cancelar", Size = new Size(92, 34), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            cancel.Location = new Point(ClientSize.Width - 206, ClientSize.Height - 48);
            ThemeManager.ConfigureSmoothButton(cancel, _palette, ButtonVariant.Secondary, 9);
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            var accept = new Button { Text = "Agregar", Size = new Size(96, 34), Anchor = AnchorStyles.Bottom | AnchorStyles.Right, Enabled = false };
            accept.Location = new Point(ClientSize.Width - 106, ClientSize.Height - 48);
            ThemeManager.ConfigureSmoothButton(accept, _palette, ButtonVariant.Primary, 9);
            accept.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };

            _items.SelectedIndexChanged += (s, e) => remove.Enabled = _items.SelectedIndex >= 0;
            Controls.AddRange(new Control[] { title, subtitle, addFiles, addFolders, remove, _items, _summary, cancel, accept });

            _items.SelectedIndexChanged += (s, e) => { };
            Shown += (s, e) => UpdateSummary(accept);
        }

        private void AddFiles()
        {
            using (var dialog = new OpenFileDialog
            {
                Multiselect = true,
                Title = "Seleccionar archivos",
                CheckFileExists = true,
                CheckPathExists = true
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    AddPaths(dialog.FileNames);
            }
        }

        private void AddFolders()
        {
            if (_selectFolders == null) return;
            try { AddPaths(_selectFolders()); }
            catch (Exception ex) { ModernAlertDialog.ShowError(this, "No se pudieron seleccionar las carpetas", ex.Message); }
        }

        private void AddPaths(IEnumerable<string> paths)
        {
            if (paths == null) return;
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
                    continue;
                if (_selected.Any(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _selected.Add(path);
                bool folder = Directory.Exists(path);
                _items.Items.Add((folder ? "📁  " : "📄  ") + Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "    —    " + path);
            }
            UpdateSummary();
        }

        private void RemoveSelected()
        {
            int index = _items.SelectedIndex;
            if (index < 0 || index >= _selected.Count) return;
            _selected.RemoveAt(index);
            _items.Items.RemoveAt(index);
            UpdateSummary();
        }

        private void UpdateSummary(Button accept = null)
        {
            int files = _selected.Count(x => File.Exists(x));
            int folders = _selected.Count(x => Directory.Exists(x));
            _summary.Text = _selected.Count == 0
                ? "Aún no has agregado elementos."
                : _selected.Count + " elementos · " + files + " archivos · " + folders + " carpetas";
            if (accept != null) accept.Enabled = _selected.Count > 0;
            foreach (Control control in Controls)
                if (control is Button && ((Button)control).Text == "Agregar")
                    ((Button)control).Enabled = _selected.Count > 0;
        }
    }
}
