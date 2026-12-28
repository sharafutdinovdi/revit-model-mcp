using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using RevitModelMcp.Core.Connect;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.ConnectSetup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            Loc.Use(Loc.Resolve(new LanguageStore(LanguageStore.DefaultPath).Load(out _), CultureInfo.CurrentUICulture));
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"The language file could not be read. The interface stays English. {exception.GetType().Name}: {exception.Message}");
        }
        try
        {
            var server = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server", McpServerSpec.ExecutableName));
            if (!File.Exists(server)) throw new IOException(Loc.Source("The bundled server is missing. Repair the Model MCP installation."));
            var connection = new InstallerConnect(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                McpServerSpec.ForExecutable(server), Environment.GetEnvironmentVariable("PATH"),
                codexHome: McpClientLocator.CodexHome);
            Application.Run(new ConnectWindow(connection));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(Loc.F("AI apps were not connected. {0}", Loc.Message(exception.Message)), "Model MCP", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal sealed class ConnectWindow : Form
{
    public ConnectWindow(InstallerConnect connection)
    {
        Text = Loc.T("Model MCP: Connect AI apps");
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(840, 490);
        MinimumSize = new Size(720, 450);
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), RowCount = 6, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = Loc.T("Choose the apps to connect"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 12) });
        layout.Controls.Add(new Label { Text = Loc.T("Nothing is selected by default. Only checked apps will be changed."), AutoSize = true, MaximumSize = new Size(790, 0), Margin = new Padding(0, 0, 0, 8) });
        layout.Controls.Add(new Label { Text = Loc.T("Model MCP adds one entry to the app's settings; you can remove it later in Revit under Connect AI app"), AutoSize = true, MaximumSize = new Size(790, 0), Margin = new Padding(0, 0, 0, 12) });
        var apps = new ListView { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false, ShowItemToolTips = true, AccessibleName = Loc.T("Detected AI apps") };
        apps.Columns.Add(Loc.T("AI app"), 240);
        apps.Columns.Add(Loc.T("Result"), 520);
        foreach (var target in connection.Targets) apps.Items.Add(new ListViewItem(new[] { target.DisplayName, Loc.T("Not selected") }) { Tag = target });
        if (connection.ClaudeExecutable is not null) apps.Items.Add(new ListViewItem(new[] { Loc.T("Claude Code (user scope)"), Loc.T("Not selected") }));
        layout.Controls.Add(apps);
        layout.Controls.Add(new Label
        {
            Text = apps.Items.Count == 0
                ? Loc.T("No supported apps detected. Install an app, then use Connect AI app in Revit.")
                : Loc.F("Restart the connected apps. Then open a model in Revit and ask your AI app: \"{0}\"", ConnectRow.Question),
            AutoSize = true,
            MaximumSize = new Size(790, 0),
            Margin = new Padding(0, 12, 0, 12)
        });
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Text = Loc.T("Close"), AutoSize = true, DialogResult = DialogResult.Cancel };
        var connect = new Button { Text = Loc.T("Connect selected apps"), AutoSize = true, Enabled = apps.Items.Count > 0 };
        buttons.Controls.Add(close);
        buttons.Controls.Add(connect);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        CancelButton = close;
        AcceptButton = connect;
        var busy = false;
        FormClosing += (_, eventArgs) => eventArgs.Cancel = busy;
        connect.Click += async (_, _) =>
        {
            var selected = apps.CheckedItems.Cast<ListViewItem>().ToArray();
            if (selected.Length == 0) return;
            busy = true;
            connect.Enabled = close.Enabled = apps.Enabled = false;
            try
            {
                foreach (var item in selected)
                {
                    item.SubItems[1].Text = Loc.T("Connecting...");
                    var result = await Task.Run(() => item.Tag is McpClientTarget target ? connection.Connect(target) : connection.ConnectClaudeCode());
                    item.SubItems[1].Text = result;
                    item.ToolTipText = result;
                    item.Checked = false;
                }
            }
            finally
            {
                busy = false;
                connect.Enabled = close.Enabled = apps.Enabled = true;
            }
        };
    }
}
