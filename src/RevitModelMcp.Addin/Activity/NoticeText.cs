using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Activity;

/// <summary>
/// A notice of several English messages. The log keeps the English text; the pane and the dialogs show each
/// message in the interface language, which <see cref="Loc.Message"/> cannot do for a joined text.
/// </summary>
internal sealed class NoticeText(params string[] messages)
{
    internal string English => string.Join(" ", messages);
    internal string Shown => string.Join(" ", messages.Select(Loc.Message));

    internal NoticeText With(string message) => new([.. messages, message]);
}
