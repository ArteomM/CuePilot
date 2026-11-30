using Avalonia.Controls;

namespace Replio.Android.Views;

/// <summary>
/// The list of meetings on Home. A row that scrolls away keeps its card, and the next meeting that scrolls in gets that
/// card with its own text. Avalonia's list empties a row it puts aside, so every meeting scrolled into view got a card
/// made anew from the template (its button, check box, five lines of text and their bindings): most of the memory a
/// scroll took and the garbage collections that made it stutter (2026-11-30, «подлагивает скроллинг»).
/// </summary>
public sealed class MeetingList : ListBox
{
#if REPLIO_DEMO
    /// <summary>CI scroll probe: false lists the old way (a new card for every meeting scrolled in), to compare.</summary>
    internal static bool KeepCards = true;
#else
    private const bool KeepCards = true;
#endif

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        // The row still shows the meeting it had: give it the new one (the list only fills an empty row).
        if (KeepCards && container is ContentControl row && !ReferenceEquals(row.Content, item))
        {
            row.SetCurrentValue(ContentControl.ContentProperty, item);
        }

        base.PrepareContainerForItemOverride(container, item, index);
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        if (KeepCards && container is ListBoxItem)
        {
            return;
        }

        base.ClearContainerForItemOverride(container);
    }
}
