using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace A11yCapture;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new CaptureApp());
    }
}

internal sealed class Settings
{
    public string Destination { get; set; } = "";
    public string Project { get; set; } = "";
    public string Issue { get; set; } = "";
    public string Occurrence { get; set; } = "Main";
    public string SourceUrl { get; set; } = "";
    public bool CopyClipboard { get; set; } = true;
}

internal sealed record Evidence(
    string capture_id, string project, string issue_ref, string occurrence,
    string source_url, string note, DateTimeOffset captured_at_utc,
    string source_png, string sha256, int width, int height,
    int screen_x, int screen_y, string schema_version = "1.0");
internal sealed record Job(string destination, string capture_id);
internal sealed record HistoryItem(string Id, string Project, string Issue, string State, string Folder);
internal sealed record SyncResult(int Copied, int Pending, string Error);

internal static class Store
{
    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "A11yCapture");
    public static readonly string Captures = Path.Combine(Root, "captures");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static string SettingsPath => Path.Combine(Root, "settings.json");

    public static Settings Load()
    {
        Directory.CreateDirectory(Captures);
        try { return Read<Settings>(SettingsPath); }
        catch { return new Settings(); }
    }

    public static T Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? throw new IOException("JSON vacío: " + path);

    static void WriteJson<T>(string path, T value)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static void Save(Settings settings) => WriteJson(SettingsPath, settings);

    static string Safe(string text)
    {
        var s = Regex.Replace(text.Trim(), @"[^a-zA-Z0-9_-]+", "-").Trim('-');
        return s.Length == 0 ? "unassigned" : s[..Math.Min(48, s.Length)];
    }

    static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    public static string Capture(Bitmap image, Rectangle screenRegion, Settings settings, string note)
    {
        if (string.IsNullOrWhiteSpace(settings.Destination)) throw new IOException("Selecciona un destino.");
        Directory.CreateDirectory(Captures);
        var now = DateTimeOffset.UtcNow;
        var id = $"{Safe(settings.Project)}_{Safe(settings.Issue)}_{now:yyyyMMddTHHmmssfffZ}_{Guid.NewGuid():N}";
        var folder = Path.Combine(Captures, id);
        Directory.CreateDirectory(folder);
        var png = Path.Combine(folder, id + ".png");
        image.Save(png, ImageFormat.Png);
        var evidence = new Evidence(id, settings.Project.Trim(), settings.Issue.Trim(),
            settings.Occurrence, settings.SourceUrl.Trim(), note.Trim(), now,
            id + ".png", Hash(png), image.Width, image.Height, screenRegion.X, screenRegion.Y);
        WriteJson(Path.Combine(folder, id + ".json"), evidence);
        WriteJson(Path.Combine(folder, "pending.json"), new Job(settings.Destination, id));
        return id;
    }

    // Existing originals are never replaced; an identical file is a safe retry.
    static void CopyOriginal(string source, string target)
    {
        if (File.Exists(target))
        {
            if (Hash(source) != Hash(target))
                throw new IOException("Existe un original distinto con el mismo nombre: " + Path.GetFileName(target));
            return;
        }
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temp);
            File.Move(temp, target, false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static SyncResult Sync()
    {
        Directory.CreateDirectory(Captures);
        int copied = 0, pending = 0;
        string error = "";
        foreach (var folder in Directory.EnumerateDirectories(Captures))
        {
            var marker = Path.Combine(folder, "pending.json");
            if (!File.Exists(marker)) continue;
            try
            {
                var job = Read<Job>(marker);
                if (job.capture_id != Path.GetFileName(folder))
                    throw new IOException("Identificador de captura inconsistente.");
                if (!Directory.Exists(job.destination))
                    throw new IOException("Destino no disponible: " + job.destination);
                var output = Path.Combine(job.destination, "originals");
                Directory.CreateDirectory(output);
                var id = job.capture_id;
                var png = Path.Combine(folder, id + ".png");
                var manifest = Path.Combine(folder, id + ".json");
                var evidence = Read<Evidence>(manifest);
                if (evidence.capture_id != id || evidence.source_png != id + ".png" ||
                    Hash(png) != evidence.sha256)
                    throw new IOException("Integridad del original no verificada.");
                CopyOriginal(png, Path.Combine(output, id + ".png"));
                // Publish the manifest last. Drive itself may sync in another order.
                CopyOriginal(manifest, Path.Combine(output, id + ".json"));
                File.Move(marker, Path.Combine(folder, "copied.json"), true);
                copied++;
            }
            catch (Exception ex) { pending++; error = ex.Message; }
        }
        return new SyncResult(copied, pending, error);
    }

    public static List<HistoryItem> History()
    {
        Directory.CreateDirectory(Captures);
        var result = new List<HistoryItem>();
        foreach (var folder in Directory.EnumerateDirectories(Captures))
        {
            var id = Path.GetFileName(folder);
            try
            {
                var evidence = Read<Evidence>(Path.Combine(folder, id + ".json"));
                var state = File.Exists(Path.Combine(folder, "copied.json")) ? "Copiado al destino" :
                    File.Exists(Path.Combine(folder, "pending.json")) ? "Pendiente" : "Solo local";
                result.Add(new HistoryItem(id, evidence.project, evidence.issue_ref, state, folder));
            }
            catch { result.Add(new HistoryItem(id, "", "", "Incompleto (local)", folder)); }
        }
        return result.OrderByDescending(x => Directory.GetCreationTimeUtc(x.Folder)).ToList();
    }
}

internal sealed class RegionPicker : Form
{
    readonly Bitmap screenshot;
    readonly Bitmap shaded;
    Point start, current;
    bool dragging;
    public Rectangle Selection { get; private set; }

    public RegionPicker(Bitmap screenshot, Rectangle bounds)
    {
        this.screenshot = screenshot;
        shaded = new Bitmap(screenshot);
        using (var g = Graphics.FromImage(shaded))
        using (var brush = new SolidBrush(Color.FromArgb(145, 0, 0, 0)))
            g.FillRectangle(brush, 0, 0, shaded.Width, shaded.Height);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        KeyPreview = true;
        Shown += (_, _) => { Bounds = bounds; Activate(); Focus(); };
    }

    Point Clamp(Point p) => new(Math.Clamp(p.X, 0, screenshot.Width), Math.Clamp(p.Y, 0, screenshot.Height));
    Rectangle Selected() => Rectangle.FromLTRB(Math.Min(start.X, current.X), Math.Min(start.Y, current.Y),
        Math.Max(start.X, current.X), Math.Max(start.Y, current.Y));

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(shaded, 0, 0);
        if (dragging)
        {
            var r = Selected();
            if (r.Width > 0 && r.Height > 0)
            {
                e.Graphics.DrawImage(screenshot, r, r, GraphicsUnit.Pixel);
                using var pen = new Pen(Color.FromArgb(0, 190, 255), 2);
                e.Graphics.DrawRectangle(pen, r.X, r.Y, Math.Max(0, r.Width - 1), Math.Max(0, r.Height - 1));
                var size = $"{r.Width} × {r.Height} px";
                TextRenderer.DrawText(e.Graphics, size, Font,
                    new Point(r.X + 5, Math.Max(0, r.Y - 24)), Color.White, Color.FromArgb(22, 32, 46));
            }
        }
        else
        {
            const string hint = "Arrastra para seleccionar una región   •   Esc para cancelar";
            var measured = TextRenderer.MeasureText(hint, Font);
            TextRenderer.DrawText(e.Graphics, hint, Font,
                new Point(Math.Max(10, (ClientSize.Width - measured.Width) / 2), 24),
                Color.White, Color.FromArgb(22, 32, 46));
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        start = current = Clamp(e.Location);
        dragging = true;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging) return;
        current = Clamp(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging || e.Button != MouseButtons.Left) return;
        current = Clamp(e.Location);
        Selection = Selected();
        dragging = false;
        Capture = false;
        if (Selection.Width < 2 || Selection.Height < 2) { Invalidate(); return; }
        DialogResult = DialogResult.OK;
        Close();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) shaded.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class CaptureApp : Form
{
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const int HotkeyId = 501;
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
    readonly Settings settings;
    readonly TextBox destination = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "Carpeta de destino" };
    readonly TextBox project = new() { Dock = DockStyle.Fill, AccessibleName = "Proyecto" };
    readonly TextBox issue = new() { Dock = DockStyle.Fill, AccessibleName = "Referencia de issue" };
    readonly TextBox url = new() { Dock = DockStyle.Fill, AccessibleName = "URL de evidencia" };
    readonly TextBox note = new() { Dock = DockStyle.Fill, AccessibleName = "Nota opcional" };
    readonly ComboBox occurrence = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Ocurrencia" };
    readonly CheckBox clipboard = new() { Text = "Copiar captura al portapapeles", AutoSize = true };
    readonly CheckBox delay = new() { Text = "Esperar 3 segundos", AutoSize = true };
    readonly Label status = new() { AutoSize = false, Dock = DockStyle.Fill, Text = "Selecciona una carpeta de Drive.", ForeColor = Color.FromArgb(28, 68, 105) };
    readonly Label shortcut = new() { AutoSize = true, Text = "Atajo: Ctrl + Alt + S" };
    readonly ListView history = new() { View = View.Details, FullRowSelect = true, MultiSelect = false, Dock = DockStyle.Fill, AccessibleName = "Historial de capturas" };
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer retry = new() { Interval = 20000 };
    bool busy, syncing, registered, exiting;

    public CaptureApp()
    {
        settings = Store.Load();
        Text = "A11y Capture · Evidence collector";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(243, 246, 251);
        MinimumSize = new Size(700, 630);
        Size = new Size(880, 760);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = SystemIcons.Application;
        destination.Text = settings.Destination;
        project.Text = settings.Project;
        issue.Text = settings.Issue;
        url.Text = settings.SourceUrl;
        clipboard.Checked = settings.CopyClipboard;
        occurrence.Items.AddRange(new object[] { "Main", "OO", "Sin asignar" });
        occurrence.SelectedItem = occurrence.Items.Contains(settings.Occurrence) ? settings.Occurrence : "Main";

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 2, RowCount = 12 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 12; i++)
            layout.RowStyles.Add(i == 10 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

        var title = new Label { Text = "A11y Capture", Font = new Font("Segoe UI", 23, FontStyle.Bold), AutoSize = true, ForeColor = Color.FromArgb(19, 40, 67) };
        Span(layout, title, 0);
        Span(layout, new Label { Text = "Captura una región. Conserva el original. Envía la evidencia a Drive.", AutoSize = true, Margin = new Padding(3, 0, 3, 12) }, 1);

        var pathRow = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.Controls.Add(destination, 0, 0);
        pathRow.Controls.Add(Button("Elegir carpeta", ChooseDestination), 1, 0);
        Field(layout, "Destino Drive", pathRow, 2);
        Field(layout, "Proyecto", project, 3);
        Field(layout, "Issue / ID", issue, 4);
        Field(layout, "Ocurrencia", occurrence, 5);
        Field(layout, "URL (opcional)", url, 6);
        Field(layout, "Nota (opcional)", note, 7);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        actions.Controls.Add(Button("Capturar región", async () => await Take(false), true));
        actions.Controls.Add(Button("Pantalla completa", async () => await Take(true)));
        actions.Controls.Add(delay);
        actions.Controls.Add(clipboard);
        Span(layout, actions, 8);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        toolbar.Controls.Add(shortcut);
        toolbar.Controls.Add(Button("Reintentar pendientes", async () => await SyncNow()));
        toolbar.Controls.Add(Button("Abrir destino", () => OpenFolder(destination.Text)));
        toolbar.Controls.Add(Button("Ver original local", OpenSelected));
        Span(layout, toolbar, 9);

        history.Columns.Add("Proyecto", 145);
        history.Columns.Add("Issue", 125);
        history.Columns.Add("Estado", 170);
        history.Columns.Add("ID de captura", 280);
        history.DoubleClick += (_, _) => OpenSelected();
        Span(layout, history, 10);
        status.Height = 50;
        Span(layout, status, 11);
        Controls.Add(layout);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Capturar región", null, async (_, _) => await Take(false));
        menu.Items.Add("Mostrar A11y Capture", null, (_, _) => ShowWindow());
        menu.Items.Add("Salir", null, (_, _) => { exiting = true; Close(); });
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "A11y Capture · Ctrl+Alt+S", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => ShowWindow();
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized && !busy) Hide(); };
        FormClosing += (_, _) =>
        {
            exiting = true;
            retry.Stop();
            try { Store.Save(Snapshot()); } catch { }
            tray.Visible = false;
        };
        FormClosed += (_, _) => { tray.Dispose(); retry.Dispose(); menu.Dispose(); };
        retry.Tick += async (_, _) => await SyncNow();
        Shown += async (_, _) => { RefreshHistory(); retry.Start(); await SyncNow(); };
    }

    static void Span(TableLayoutPanel layout, Control control, int row)
    {
        layout.Controls.Add(control, 0, row);
        layout.SetColumnSpan(control, 2);
    }

    static void Field(TableLayoutPanel layout, string label, Control control, int row)
    {
        layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 7) }, 0, row);
        layout.Controls.Add(control, 1, row);
    }

    static Button Button(string title, Action action, bool primary = false)
    {
        var b = new Button { Text = title, AutoSize = true, Padding = new Padding(7, 4, 7, 4), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
        if (primary) { b.BackColor = Color.FromArgb(24, 88, 171); b.ForeColor = Color.White; }
        b.Click += (_, _) => action();
        return b;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        registered = RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.S);
        shortcut.Text = registered ? "Atajo: Ctrl + Alt + S" : "Atajo ocupado: usa el botón";
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (registered) UnregisterHotKey(Handle, HotkeyId);
        registered = false;
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
            BeginInvoke(new Action(async () => await Take(false)));
        base.WndProc(ref m);
    }

    Settings Snapshot() => new()
    {
        Destination = destination.Text, Project = project.Text, Issue = issue.Text,
        Occurrence = occurrence.SelectedItem?.ToString() ?? "Sin asignar",
        SourceUrl = url.Text, CopyClipboard = clipboard.Checked
    };

    void ChooseDestination()
    {
        using var dialog = new FolderBrowserDialog { Description = "Selecciona la carpeta sincronizada de Google Drive", UseDescriptionForTitle = true };
        if (Directory.Exists(destination.Text)) dialog.SelectedPath = destination.Text;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        destination.Text = dialog.SelectedPath;
        try { Store.Save(Snapshot()); status.Text = "Destino guardado. Google Drive gestiona la sincronización."; }
        catch (Exception ex) { status.Text = "No se pudo guardar la configuración: " + ex.Message; }
    }

    void ShowWindow() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    void OpenFolder(string folder)
    {
        if (!Directory.Exists(folder)) { MessageBox.Show("La carpeta no está disponible."); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    void OpenSelected()
    {
        if (history.SelectedItems.Count > 0 && history.SelectedItems[0].Tag is HistoryItem item)
            OpenFolder(item.Folder);
    }

    async Task Take(bool entire)
    {
        if (busy || exiting) return;
        if (string.IsNullOrWhiteSpace(destination.Text))
        {
            ShowWindow();
            MessageBox.Show(this, "Selecciona primero una carpeta de destino. No se enviará ninguna captura sin ella.");
            return;
        }
        busy = true;
        var config = Snapshot();
        var annotation = note.Text;
        bool wasVisible = Visible && WindowState != FormWindowState.Minimized;
        try
        {
            Store.Save(config);
            Hide();
            await Task.Delay(delay.Checked ? 3200 : 250);
            if (exiting) return;
            var bounds = SystemInformation.VirtualScreen;
            using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(full))
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);

            var region = new Rectangle(0, 0, full.Width, full.Height);
            if (!entire)
            {
                using var picker = new RegionPicker(full, bounds);
                if (picker.ShowDialog() != DialogResult.OK) { status.Text = "Captura cancelada."; return; }
                region = picker.Selection;
            }

            using var cropped = full.Clone(region, PixelFormat.Format32bppArgb);
            var actual = new Rectangle(bounds.X + region.X, bounds.Y + region.Y, region.Width, region.Height);
            var id = Store.Capture(cropped, actual, config, annotation);
            status.Text = "Original guardado localmente. Copiando al destino…";
            if (config.CopyClipboard)
            {
                try { Clipboard.SetImage(cropped); }
                catch { status.Text = "Original guardado. No se pudo copiar al portapapeles."; }
            }
            note.Clear();
            RefreshHistory();
            if (!wasVisible) tray.ShowBalloonTip(2500, "Captura guardada", id, ToolTipIcon.Info);
            await SyncNow();
        }
        catch (Exception ex)
        {
            status.Text = "Error: " + ex.Message;
            if (!wasVisible) tray.ShowBalloonTip(3500, "A11y Capture", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            busy = false;
            if (wasVisible && !exiting) ShowWindow();
        }
    }

    async Task SyncNow()
    {
        if (syncing || exiting) return;
        syncing = true;
        try
        {
            var result = await Task.Run(Store.Sync);
            if (exiting || IsDisposed) return;
            if (result.Pending > 0)
                status.Text = $"{result.Pending} pendiente(s). Se reintenta automáticamente. {result.Error}";
            else if (result.Copied > 0)
                status.Text = $"{result.Copied} copiada(s) al destino. Verifica la sincronización de Google Drive.";
            else if (!busy && string.IsNullOrWhiteSpace(destination.Text))
                status.Text = "Selecciona una carpeta de Google Drive para comenzar.";
            RefreshHistory();
        }
        catch (Exception ex) { if (!exiting) status.Text = "Error de copia: " + ex.Message; }
        finally { syncing = false; }
    }

    void RefreshHistory()
    {
        history.BeginUpdate();
        try
        {
            history.Items.Clear();
            foreach (var h in Store.History().Take(200))
                history.Items.Add(new ListViewItem(new[] { h.Project, h.Issue, h.State, h.Id }) { Tag = h });
        }
        finally { history.EndUpdate(); }
    }
}
