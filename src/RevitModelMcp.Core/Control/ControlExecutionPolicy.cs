namespace RevitModelMcp.Core.Control;

public static class ControlExecutionPolicy
{
    internal static readonly string[] PackCommands =
    [
        PackBridgeRoutes.Review, PackBridgeRoutes.Apply, PackBridgeRoutes.Describe, PackBridgeRoutes.Export,
        PackBridgeRoutes.PrepareFileRun, PackBridgeRoutes.QueueFileRun, PackBridgeRoutes.Stage, PackBridgeRoutes.Fetch
    ];

    internal static bool IsPackCommand(string command) => command is PackBridgeRoutes.Review or PackBridgeRoutes.Apply or
        PackBridgeRoutes.Describe or PackBridgeRoutes.Export or PackBridgeRoutes.PrepareFileRun or PackBridgeRoutes.QueueFileRun or
        PackBridgeRoutes.Stage or PackBridgeRoutes.Fetch;

    internal static bool IsManagedRun(string command) => command is PackBridgeRoutes.PrepareFileRun or PackBridgeRoutes.QueueFileRun;

    // Scripts and batches can switch views or documents through the Revit API.
    public static bool CanExecuteFromIdling(string command) => command is not
        ("activate-view" or "activate-document" or "open-document" or "new-document" or
         "close-document" or "close-views" or "show" or "execute-code" or "run-tool" or
         "batch" or "process-models" or PackBridgeRoutes.QueueFileRun);

    public const string ViewChangeDeferredMessage =
        "Revit refused the view change for now. Repeat the call when Revit is ready.";
}
