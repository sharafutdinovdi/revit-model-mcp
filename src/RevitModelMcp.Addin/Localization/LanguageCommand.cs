using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using JetBrains.Annotations;
using Nice3point.Revit.Toolkit.External;

namespace RevitModelMcp.Localization;

/// <summary>Opens the choice of the interface language.</summary>
[Transaction(TransactionMode.Manual)]
[UsedImplicitly]
public sealed class LanguageCommand : ExternalCommand
{
    public override void Execute()
    {
        var window = new LanguageWindow(Application.Application.Language.ToString());
        new WindowInteropHelper(window).Owner = Application.MainWindowHandle;
        window.ShowDialog();
    }
}
