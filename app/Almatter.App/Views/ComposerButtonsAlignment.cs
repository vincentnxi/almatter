using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Almatter.App.Views;

/// <summary>
/// Keeps a composer's buttons centred on the height of one line of its text.
/// The buttons sit at the bottom of the composer, so they stay beside the
/// last line as the text grows; a fixed margin only centred them for one
/// text size, and the user's text size runs from 12 to 22. The margin is
/// worked out from the line height the text box actually lays out, so it
/// holds for every size and font.
/// </summary>
internal static class ComposerButtonsAlignment
{
    /// <param name="oneLineTall">Kept as tall as the composer with a single line of text: the Send key beside it, on a theme drawn in relief.</param>
    public static void Attach(TextBox box, Control buttons, Control? oneLineTall = null)
    {
        // Background priority: after the text box has laid its text out
        // again, so the line height read is the current one.
        void Schedule() => Dispatcher.UIThread.Post(() => Align(box, buttons, oneLineTall), DispatcherPriority.Background);

        box.TemplateApplied += (_, _) => Schedule();
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TemplatedControl.FontSizeProperty
                || e.Property == TemplatedControl.FontFamilyProperty
                || e.Property == TemplatedControl.PaddingProperty)
                Schedule();
        };
        buttons.SizeChanged += (_, _) => Schedule();
        Schedule();
    }

    private static void Align(TextBox box, Control buttons, Control? oneLineTall)
    {
        var lines = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.TextLayout.TextLines;
        var buttonsHeight = buttons.Bounds.Height;
        if (lines is null || lines.Count == 0 || buttonsHeight <= 0)
            return;

        oneLineTall?.Height = Math.Ceiling(lines[^1].Height + box.Padding.Top + box.Padding.Bottom);

        // Negative when the line is shorter than the buttons: they then
        // overhang the text box evenly above and below, still centred.
        var overhang = (lines[^1].Height - buttonsHeight) / 2;
        var top = box.Padding.Top + box.BorderThickness.Top + overhang;
        var bottom = box.Padding.Bottom + box.BorderThickness.Bottom + overhang;

        var current = buttons.Margin;
        if (Math.Abs(current.Top - top) < 0.01 && Math.Abs(current.Bottom - bottom) < 0.01)
            return;
        buttons.Margin = new Thickness(current.Left, top, current.Right, bottom);
    }
}
