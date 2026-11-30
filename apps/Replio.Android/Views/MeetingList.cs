using Avalonia.Controls;
using ReplioDesktop.ViewModels;

namespace Replio.Android.Views;

/// <summary>
/// The list of meetings on Home. A row that scrolls away keeps its card, and the next meeting that scrolls in gets that
/// card with its own text. Avalonia's list empties a row it puts aside, so every meeting scrolled into view got a card
/// made anew from the template (its button, check box, five lines of text and their bindings): most of the memory a
/// scroll took and the garbage collections that made it stutter (2026-11-30, «подлагивает скроллинг»; CI probe: 51 MB
/// and 12 collections for 120 meetings scrolled before, 4 MB and 1 after).
/// Day headings have rows of their own, so a heading's row never turns into a card's row (a new card and a new height).
/// </summary>
public sealed class MeetingList : ListBox
{
    private static readonly object HeadingRow = new();

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        bool needs = base.NeedsContainerOverride(item, index, out recycleKey);
        if (needs && item is SessionGroupHeader)
        {
            recycleKey = HeadingRow;
        }

        return needs;
    }

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        // The row still shows the meeting it had: give it the new one (the list only fills an empty row).
        if (container is ContentControl row && !ReferenceEquals(row.Content, item))
        {
            row.SetCurrentValue(ContentControl.ContentProperty, item);
        }

        base.PrepareContainerForItemOverride(container, item, index);
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        if (container is ListBoxItem)
        {
            return;
        }

        base.ClearContainerForItemOverride(container);
    }
}
