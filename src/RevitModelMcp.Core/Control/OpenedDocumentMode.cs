namespace RevitModelMcp.Core.Control;

public static class OpenedDocumentMode
{
    public const string Normal = "normal";

    public static bool IsDetachedMode(string mode) => mode.StartsWith("detached", StringComparison.Ordinal);

    /// <summary>
    /// Returns what happened on open. A detached mode requested for a model that Revit does not detach opens it normally.
    /// A model that discarded its worksets on detach can report IsDetached as false, so opening a central model
    /// with a detach option counts as well.
    /// </summary>
    public static string Describe(string requestedMode, bool isDetached, bool detachedFromCentral) =>
        IsDetachedMode(requestedMode) && !isDetached && !detachedFromCentral ? Normal : requestedMode;
}
