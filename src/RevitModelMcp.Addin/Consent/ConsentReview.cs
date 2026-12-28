using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Consent;

/// <summary>What a person reads before an approval. Text from an AI app or a pack passes through DisplayText first.</summary>
internal sealed record ConsentReview(string Heading, string? Model, IReadOnlyList<ConsentFact> Facts, string? Source, string Verb, string Binding)
{
    internal string Warning { get; init; } =
        Loc.T("This code can change your model and files, run programs and send data with your Windows account. Undo in Revit does not bring back saved files or data that was sent.");

    /// <summary>Tools of a pack with their current and new source, shown instead of <see cref="Source"/>.</summary>
    internal IReadOnlyList<ConsentChange> Changes { get; init; } = [];

    /// <summary>True when the approval is kept until Revit closes.</summary>
    internal bool Remembered { get; init; }

    /// <summary>The model and the facts as plain text for a chat.</summary>
    internal string Details => string.Join("\n", Facts.Select(fact => fact.ChatText).Prepend(ModelLine).OfType<string>());

    internal string? ModelLine => Model is null ? null : Loc.F("Model: {0}", Model);
}

/// <summary>A sentence, a short value after its label, or a block of text under its label.</summary>
internal sealed record ConsentFact(string Label, string? Value = null, bool IsBlock = false)
{
    /// <summary>The value for a chat, when it differs from what the window in Revit shows.</summary>
    internal string? ChatValue { get; init; }

    internal string ChatText => Value is null ? Label : Label + (IsBlock ? "\n" : ": ") + (ChatValue ?? Value);
}

internal sealed record ConsentChange(string Name, string? Before, string? After);
