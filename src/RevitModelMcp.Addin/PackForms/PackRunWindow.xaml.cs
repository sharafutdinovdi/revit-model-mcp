using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Ui.Kit;
using Color = System.Windows.Media.Color;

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
    private readonly string _documentId;
    private readonly string _documentTitle;
    private readonly Func<ToolDefinition, string, string, IReadOnlyDictionary<string, string>, Window?, bool>? _approveManagedInputs;
    private PackRunInputs _inputs = PackRunInputs.Empty;
    private PackRunArguments? _previewArguments;
    private string? _outputRoot;
    private CancellationTokenSource? _cancellation;
    private PackRunReceipt? _preview;
    private PackRunReceipt? _receipt;
    private string? _error;
    private string? _phase;
    private bool _selecting;

    internal PackRunWindow(ToolDefinition tool, ToolPresentation presentation, string documentId, string documentTitle, string? refusal,
        Func<ToolDefinition, string, string, IReadOnlyDictionary<string, string>, Window?, bool>? approveManagedInputs = null,
        Func<ToolDefinition, IReadOnlyDictionary<string, string>, Action<CommandResponse<ActionResultData>>, RibbonToolApproval>? makeApproval = null)
    {
        _tool = tool;
        _presentation = presentation;
        _entryRefusal = refusal;
        _documentId = documentId;
        _documentTitle = documentTitle;
        _approveManagedInputs = approveManagedInputs;
        _fields = tool.Form!.Where(block => block.Kind is not ("preview" or "table")).Select(block => new PackField(block)).ToArray();
        _parameters = new ToolParameterForm(tool.Parameters).Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        foreach (var field in _fields)
            if (field.Block.Kind == "options" && field.Option is null && _parameters.TryGetValue(field.Block.Name, out var parameter) && parameter.Type == "boolean")
                field.Option = false;
        _needsPreview = tool.Form!.Any(block => block.Kind == "preview");
        _host = new PackRunHost(documentId, makeApproval);
        if (refusal is null) _host.Initialize();
        InitializeComponent();
        Icon = AppDialog.LoadAppIcon();
        HouseTheme.Attach(this);
        Title = presentation.Label;
        Heading.Text = presentation.Label;
        Heading.Focusable = true;
        Loaded += (_, _) => Heading.Focus();
        ContextLabel.Text = documentTitle;
        if (!_needsPreview)
        {
            Width = 560;
            MinWidth = 480;
            Height = 460;
            InputRail.Width = double.NaN;
            InputRail.BorderThickness = new Thickness(0);
            System.Windows.Controls.Grid.SetColumnSpan(InputRail, 2);
            System.Windows.Controls.Grid.SetRow(Body, 1);
            System.Windows.Controls.Grid.SetColumn(Body, 0);
            System.Windows.Controls.Grid.SetColumnSpan(Body, 2);
        }
        var icon = new Image { Width = 26, Height = 26 };
        var iconFrame = new Border { Child = icon, CornerRadius = new CornerRadius(6) };
        void RefreshHeaderIcon()
        {
            icon.Source = ToolIcons.Load(_presentation, 32, KitTheme.IsDark, _tool.Name);
            var backed = KitTheme.IsDark && !string.IsNullOrEmpty(_presentation.LargePng);
            iconFrame.Padding = new Thickness(backed ? 4 : 0);
            iconFrame.Background = backed ? new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)) : Brushes.Transparent;
            HeaderIcon.Content = iconFrame;
        }
        RefreshHeaderIcon();
        KitTheme.ThemeChanged += RefreshHeaderIcon;
        Closed += (_, _) => KitTheme.ThemeChanged -= RefreshHeaderIcon;
        Closing += (_, eventArgs) => eventArgs.Cancel = _cancellation is not null || _selecting;
        Closed += (_, _) =>
        {
            foreach (var field in _fields) field.Input?.Dispose();
            _host.Dispose();
        };
        Render();
    }

    private bool CanRun => _entryRefusal is null && _fields.All(input => input.Error is null &&
        (input.Block.Kind != "file" || input.Block.Direction == "out" || input.Block.Required == false || input.Input is not null));

    private void WorkflowChanged()
    {
        _preview = null;
        _previewArguments = null;
        _error = null;
    }

    private bool CheckRunAccess()
    {
        _error = _entryRefusal ?? RibbonToolRunner.FormRefusal();
        if (_error is null) return true;
        _preview = null;
        _previewArguments = null;
        Render();
        return false;
    }

    private async Task ChooseFileAsync(PackField field)
    {
        if (!CheckRunAccess()) return;
        var extensions = PackField.ExtensionsFor(field.Block);
        var pattern = string.Join(";", extensions.Select(extension => "*" + extension));
        var picker = new OpenFileDialog { Filter = $"{Loc.F("Spreadsheets ({0})", pattern)}|{pattern}", CheckFileExists = true, Multiselect = false };
        if (field.InputPath is not null) picker.InitialDirectory = Path.GetDirectoryName(field.InputPath);
        if (picker.ShowDialog(this) == true) await LoadFileAsync(field, picker.FileName);
    }

    private async Task LoadFileAsync(PackField field, string fileName)
    {
        if (_cancellation is not null || _selecting || !CheckRunAccess()) return;
        var extensions = PackField.ExtensionsFor(field.Block);
        WorkflowChanged();
        ClearSelection(field);
        _inputs = _inputs.WithoutFile(_tool.Form!, field.Block.Name);
        field.RejectedName = Path.GetFileName(fileName);
        Begin(Loc.T("Checking spreadsheet"));
        PackStagedInput? staged = null;
        try
        {
            var token = _cancellation!.Token;
            staged = await Task.Run(() => PackRunInputs.Stage(fileName, extensions, token), token);
            var selected = _fields.Where(input => input.Input is not null).ToDictionary(input => input.Block.Name, input => input.Input!, StringComparer.Ordinal);
            selected.Add(field.Block.Name, staged);
            var hashes = selected.ToDictionary(input => input.Key, input => input.Value.Sha256, StringComparer.Ordinal);
            token.ThrowIfCancellationRequested();
            if (RibbonToolRunner.FormRefusal() is string refusal)
            {
                field.Error = Loc.Message(refusal);
                return;
            }
            if (_approveManagedInputs?.Invoke(_tool, _documentId, _documentTitle, hashes, this) != true)
            {
                field.Error = Loc.T("Source approval was not granted. Choose the file again to continue.");
                return;
            }
            _inputs = await Task.Run(() => PackRunInputs.Validate(_tool.Form!, selected, token, requireAll: false), token);
            field.InputPath = fileName;
            field.Input = staged;
            staged = null;
            field.RejectedName = null;
        }
        catch (OperationCanceledException) { field.Error = Loc.T("File selection stopped. Choose a file to continue."); }
        catch (InvalidDataException exception) { field.Error = Loc.Message(exception.Message); }
        catch (IOException) { field.Error = Loc.T("The spreadsheet could not be opened. Check that it exists and is not locked."); }
        catch (UnauthorizedAccessException) { field.Error = Loc.T("The spreadsheet cannot be read. Check its access permissions."); }
        catch (ArgumentException) { field.Error = Loc.T("Choose a spreadsheet at a valid local path."); }
        finally
        {
            staged?.Discard();
            End();
        }
    }

    private static void ClearSelection(PackField field)
    {
        field.Input?.Dispose();
        field.Input = null;
        field.InputPath = null;
        field.Error = null;
        field.RejectedName = null;
    }

    private void ClearOptionalFile(PackField field)
    {
        ClearSelection(field);
        WorkflowChanged();
        _inputs = _inputs.WithoutFile(_tool.Form!, field.Block.Name);
        Render();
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
                [unchecked((int)new WindowInteropHelper(this).Handle.ToInt64()), Loc.T("Choose the output folder"), 0x0041, 0]);
            if (selection is not null)
            {
                var item = selection.GetType().InvokeMember("Self", BindingFlags.GetProperty, null, selection, null);
                folder = item?.GetType().InvokeMember("Path", BindingFlags.GetProperty, null, item, null) as string;
            }
#else
            var picker = new OpenFolderDialog { Title = Loc.T("Choose the output folder"), InitialDirectory = _outputRoot ?? PackRunArguments.RunRoot };
            if (picker.ShowDialog(this) == true) folder = picker.FolderName;
#endif
        }
        catch (Exception)
        {
            _error = Loc.Source("The folder picker could not open. The output destination has not changed.");
            Render();
        }
        if (folder is null || string.IsNullOrWhiteSpace(folder)) return;
        try { PackRunDirectory.ValidateDirectory(folder, create: false); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            _error = Loc.Source("Choose a local output folder without links or junctions.");
            Render();
            return;
        }
        _outputRoot = folder;
        WorkflowChanged();
        Render();
    }

    private async Task SelectElementsAsync(PackField field, bool pick)
    {
        if (_selecting || _cancellation is not null || !CheckRunAccess()) return;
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
        if (_selecting || _cancellation is not null || !CheckRunAccess() || !CanRun || !preview && _needsPreview && _previewArguments is null) return;
        if (!preview && _tool.Mode == "action" && _preview is { Applied: 0 }) return;
        _error = null;
        if (preview) WorkflowChanged();
        Begin(Loc.T("Checking run inputs"));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var token = _cancellation!.Token;
        CommandResponse<ActionResultData>? response = null;
        try
        {
            var arguments = await Task.Run(() => PackRunArguments.Prepare(_fields, _tool, _inputs, _outputRoot, token), token);
            if (!preview && _needsPreview && !arguments.Matches(_previewArguments!))
                throw new InvalidDataException(Loc.Source("The run inputs changed. Preview again before applying."));
            token.ThrowIfCancellationRequested();
            SetPhase(Loc.T("Waiting for Revit"));
            response = await _host.RunAsync(_tool, _presentation.TransactionMode, arguments, preview, () =>
            {
                SetPhase(preview ? Loc.T("Previewing changes in Revit") : Loc.T("Running the saved tool in Revit"));
                Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            });
            if (!response.Success || response.Data is null)
            {
                var diagnostics = response.Data?.Diagnostics?.Select(diagnostic => diagnostic.Message).Take(3) ?? [];
                throw new InvalidOperationException(string.Join(Environment.NewLine,
                    new[] { response.Error ?? Loc.Source("The saved tool refused the run.") }.Concat(diagnostics)));
            }
            SetPhase(preview ? Loc.T("Preparing preview details") : Loc.T("Preparing result and output files"));
            var receipt = await Task.Run(() => PackRunReceipt.Read(response.Data, preview, arguments, token));
            if (preview)
            {
                token.ThrowIfCancellationRequested();
                _preview = receipt with { ChangesMayRemain = RibbonToolRunner.ChangesMayRemain(response.Data) };
                _previewArguments = arguments;
            }
            else _receipt = receipt;
        }
        catch (OperationCanceledException) { _error = RunError(Loc.Source("The run stopped before completion."), response?.Data); }
        catch (PackChangedInputException exception)
        {
            var field = exception.Field;
            var name = Path.GetFileName(field.InputPath);
            ClearSelection(field);
            _inputs = _inputs.WithoutFile(_tool.Form!, field.Block.Name);
            WorkflowChanged();
            field.RejectedName = name;
            field.Error = Loc.Message(exception.Message);
        }
        catch (Exception exception)
        {
            _preview = null;
            _previewArguments = null;
            if (!preview && response is { Success: true, Data: not null })
                _receipt = new PackRunReceipt(0, 0, 0, "", response.Data.Committed == true ? Loc.T("Model changes applied") : Loc.T("Tool finished"),
                    [], [], Loc.Source("Details or files could not be produced."), Loc.T("Row counts are unavailable."), response.Data.Committed == true,
                    response.Data.Committed == true && response.Data.UndoName is not null, CountsAvailable: false);
            else _error = RunError(exception.Message, response?.Data);
        }
        finally { End(); }
    }

    /// <summary>Adds a warning to the error when Revit did not confirm what happened to the changes of the run.</summary>
    private static string RunError(string error, ActionResultData? data) =>
        data?.DocumentReceipts?.Any(receipt => receipt.Outcome == "unknown") == true
            ? Loc.Message(error) + Environment.NewLine + Loc.T("Changes may remain in the model. Check the model before you save it.")
            : error;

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
        else await RunAsync(_needsPreview && _preview is null);
    }

    private void OnSecondaryClick(object sender, RoutedEventArgs args)
    {
        if (_receipt is not null)
        {
            if (!CheckRunAccess()) return;
            _receipt = null;
            WorkflowChanged();
            Render();
            return;
        }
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
            _error = Loc.Source("The file or link could not be opened. Check that it is still available.");
            Render();
        }
    }

    private static void Announce(TextBlock label)
    {
        UIElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
