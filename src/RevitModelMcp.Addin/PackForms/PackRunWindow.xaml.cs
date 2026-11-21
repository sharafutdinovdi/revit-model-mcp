using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.PackForms;

internal sealed partial class PackRunWindow : Window
{
    private readonly ToolDefinition _tool;
    private readonly ToolPresentation _presentation;
    private readonly PackRunHost _host;
    private readonly PackField[] _fields;
    private readonly IReadOnlyDictionary<string, ToolParameterField> _parameters;
    private readonly bool _needsPreview;
    private readonly string? _entryRefusal;
    private CancellationTokenSource? _cancellation;
    private PackRunReceipt? _preview;
    private PackRunReceipt? _receipt;
    private string? _error;
    private string? _phase;
    private bool _selecting;

    internal PackRunWindow(ToolDefinition tool, ToolPresentation presentation, string documentId, string documentTitle, string? refusal)
    {
        _tool = tool;
        _presentation = presentation;
        _entryRefusal = refusal;
        _fields = tool.Form!.Where(block => block.Kind != "preview").Select(block => new PackField(block)).ToArray();
        _parameters = new ToolParameterForm(tool.Parameters).Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        foreach (var field in _fields)
            if (field.Block.Kind == "options" && field.Option is null && _parameters.TryGetValue(field.Block.Name, out var parameter) && parameter.Type == "boolean")
                field.Option = false;
        _needsPreview = tool.Form!.Any(block => block.Kind == "preview" && block.Preview != false);
        _host = new PackRunHost(documentId);
        if (refusal is null) _host.Initialize();
        InitializeComponent();
        HouseTheme.Attach(this);
        Icon = AppDialog.LoadAppIcon();
        Heading.Text = presentation.Label;
        Heading.Focusable = true;
        Loaded += (_, _) => Heading.Focus();
        ContextLabel.Text = tool.Pack is null ? documentTitle : $"{tool.Pack.Name} · {documentTitle}";
        ProductFooter.Content = CatalogueChrome.Footer(this);
        if (_presentation.SmallPng.Length == 0 && _presentation.LargePng.Length == 0)
            HeaderIcon.Content = CatalogueChrome.Briefcase(32);
        else
        {
            var icon = new Image { Width = 32, Height = 32 };
            void RefreshHeaderIcon() => icon.Source = ToolIcons.Load(_presentation, 32, HouseTheme.IsDark(this));
            HeaderIcon.Content = icon;
            RefreshHeaderIcon();
            PaneTheme.Changed += RefreshHeaderIcon;
            Closed += (_, _) => PaneTheme.Changed -= RefreshHeaderIcon;
        }
        Closing += (_, eventArgs) => eventArgs.Cancel = _cancellation is not null || _selecting;
        Closed += (_, _) => _host.Dispose();
        Render();
    }

    private bool CanRun => _entryRefusal is null && _fields.All(input => input.Block.Kind != "file" ||
        input.Block.Direction == "out" || input.Input is not null);

    private void WorkflowChanged()
    {
        _preview = null;
        _error = null;
    }

    private bool CheckRunAccess()
    {
        _error = _entryRefusal ?? RibbonToolRunner.FormRefusal();
        if (_error is null) return true;
        _preview = null;
        Render();
        return false;
    }

    private async Task ChooseFileAsync(PackField field)
    {
        if (!CheckRunAccess()) return;
        var extensions = PackField.ExtensionsFor(field.Block);
        var pattern = string.Join(";", extensions.Select(extension => "*" + extension));
        var picker = new OpenFileDialog { Filter = $"Spreadsheets ({pattern})|{pattern}", CheckFileExists = true, Multiselect = false };
        if (field.Input is not null) picker.InitialDirectory = Path.GetDirectoryName(field.Input.Path);
        if (picker.ShowDialog(this) != true) return;
        if (!extensions.Contains(Path.GetExtension(picker.FileName), StringComparer.OrdinalIgnoreCase))
        {
            _error = "Choose a file with one of the listed extensions.";
            Render();
            return;
        }
        WorkflowChanged();
        Begin("Reading spreadsheet");
        try
        {
            var token = _cancellation!.Token;
            field.Input = await Task.Run(() => PackInputFile.Read(picker.FileName, token), token);
        }
        catch (OperationCanceledException) { _error = "File selection stopped. No model changes were made."; }
        catch (IOException) { _error = "The spreadsheet could not be opened. Check that it exists and is not locked."; }
        catch (UnauthorizedAccessException) { _error = "The spreadsheet cannot be read. Check its access permissions."; }
        catch (Exception exception) { _error = exception.Message; }
        finally { End(); }
    }

    private void ChooseOutput(PackField field)
    {
        if (!CheckRunAccess()) return;
        string? folder = null;
        try
        {
#if NETFRAMEWORK
            var shellType = Type.GetTypeFromProgID("Shell.Application", true)!;
            var shell = Activator.CreateInstance(shellType)!;
            var selection = shellType.InvokeMember("BrowseForFolder", BindingFlags.InvokeMethod, null, shell,
                [unchecked((int)new WindowInteropHelper(this).Handle.ToInt64()), "Choose the output folder", 0x0041, 0]);
            if (selection is not null)
            {
                var item = selection.GetType().InvokeMember("Self", BindingFlags.GetProperty, null, selection, null);
                folder = item?.GetType().InvokeMember("Path", BindingFlags.GetProperty, null, item, null) as string;
            }
#else
            var picker = new OpenFolderDialog { Title = "Choose the output folder", InitialDirectory = field.OutputFolder ?? PackRunArguments.RunRoot };
            if (picker.ShowDialog(this) == true) folder = picker.FolderName;
#endif
        }
        catch (Exception)
        {
            _error = "The folder picker could not open. The output destination has not changed.";
            Render();
        }
        if (string.IsNullOrWhiteSpace(folder)) return;
        field.OutputFolder = folder;
        WorkflowChanged();
        Render();
    }

    private async Task SelectElementsAsync(PackField field, bool pick)
    {
        if (!CheckRunAccess()) return;
        _selecting = true;
        if (pick) Hide();
        else Render();
        try
        {
            var selection = await _host.SelectionAsync(field.Block.Category, pick);
            if (selection is null) return;
            field.Elements = selection;
            WorkflowChanged();
        }
        catch (Exception exception) { _error = exception.Message; }
        finally
        {
            _selecting = false;
            if (pick) Show();
            Render();
            Activate();
        }
    }

    private async Task RunAsync(bool preview)
    {
        if (!CheckRunAccess() || !CanRun || !preview && _needsPreview && _preview is null) return;
        _error = null;
        if (preview) _preview = null;
        Begin("Checking run inputs");
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var runningTime = Stopwatch.StartNew();
        var token = _cancellation!.Token;
        CommandResponse<ActionResultData>? response = null;
        try
        {
            using var arguments = await Task.Run(() => PackRunArguments.Prepare(_fields, _tool.Parameters, token), token);
            token.ThrowIfCancellationRequested();
            SetPhase("Waiting for Revit");
            response = await _host.RunAsync(_tool, _presentation.TransactionMode, arguments, preview, () =>
            {
                SetPhase(preview ? "Previewing changes in Revit" : "Running the saved tool in Revit");
                Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            });
            if (!response.Success || response.Data is null)
            {
                var diagnostics = response.Data?.Diagnostics?.Select(diagnostic => diagnostic.Message).Take(3) ?? [];
                throw new InvalidOperationException(string.Join(Environment.NewLine,
                    new[] { response.Error ?? "The saved tool refused the run." }.Concat(diagnostics)));
            }
            SetPhase(preview ? "Preparing preview details" : "Preparing result and output files");
            var receipt = await Task.Run(() => PackRunReceipt.Read(response.Data, preview, _fields, token));
            if (preview)
            {
                token.ThrowIfCancellationRequested();
                _preview = receipt;
            }
            else _receipt = receipt;
        }
        catch (OperationCanceledException) { _error = "The run stopped before completion."; }
        catch (Exception exception)
        {
            _preview = null;
            if (!preview && response is { Success: true, Data: not null })
                _receipt = new PackRunReceipt(0, 0, 0, "", response.Data.Committed == true ? "Model changes applied" : "Tool finished",
                    [], [], "Details or files could not be produced. " + exception.Message, "Row counts are unavailable.", response.Data.Committed == true,
                    response.Data.Committed == true && response.Data.UndoName is not null, CountsAvailable: false);
            else _error = exception.Message;
        }
        finally
        {
            var remaining = TimeSpan.FromMilliseconds(600) - runningTime.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                Secondary.IsEnabled = false;
                await Task.Delay(remaining);
            }
            End();
        }
    }

    private void Begin(string phase)
    {
        _cancellation = new CancellationTokenSource();
        SetPhase(phase);
    }

    private void SetPhase(string text)
    {
        _phase = text;
        Render();
    }

    private void End()
    {
        _phase = null;
        _cancellation!.Dispose();
        _cancellation = null;
        Render();
    }

    private async void OnPrimaryClick(object sender, RoutedEventArgs args)
    {
        if (_receipt is not null) Close();
        else await RunAsync(false);
    }

    private void OnSecondaryClick(object sender, RoutedEventArgs args)
    {
        if (_cancellation is null)
        {
            Close();
            return;
        }
        _cancellation.Cancel();
        _host.Stop();
        Render();
    }

    private void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception)
        {
            _error = "The file or link could not be opened. Check that it is still available.";
            Render();
        }
    }

    private static void Announce(TextBlock label)
    {
        UIElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
