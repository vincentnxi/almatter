using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.Views;

/// <summary>
/// Lets a mouse selection run across all the blocks of one message —
/// paragraphs, headings, list items, quotes, code — instead of stopping at
/// the edge of the block it started in.
///
/// Each block is its own SelectableTextBlock, and Avalonia keeps a selection
/// inside the control that was pressed. Set on the ItemsControl holding a
/// message's blocks, this watches the drag from there: the pressed block
/// still captures the pointer, so its moves bubble up here, and each move
/// works out which block the pointer is over and sets every block's own
/// selection to its share of the range. Ctrl+C and the "Copier" menu then
/// copy the whole range, blocks joined by line breaks, links kept as in
/// LinkAwareCopy. Ctrl+A selects the whole message.
///
/// Tables are left out: their cells are blocks of their own, laid side by
/// side, and a range through them has no obvious order.
/// </summary>
public static class MessageSelection
{
    public static readonly AttachedProperty<bool> SpansBlocksProperty =
        AvaloniaProperty.RegisterAttached<ItemsControl, bool>("SpansBlocks", typeof(MessageSelection));

    public static bool GetSpansBlocks(ItemsControl control) => control.GetValue(SpansBlocksProperty);

    public static void SetSpansBlocks(ItemsControl control, bool value) => control.SetValue(SpansBlocksProperty, value);

    private static readonly ConditionalWeakTable<ItemsControl, State> States = new();

    static MessageSelection()
    {
        SpansBlocksProperty.Changed.AddClassHandler<ItemsControl>((body, e) =>
        {
            if (e.NewValue is true && !States.TryGetValue(body, out _))
            {
                Attach(body);
            }
        });
    }

    /// <summary>The range, as (block, position) at the press and at the pointer now.</summary>
    private sealed class State
    {
        public List<SelectableTextBlock> Blocks = [];
        public (int Block, int Position)? Anchor;
        public (int Block, int Position) Focus;
        /// <summary>After a double click: the end of the word it picked (Anchor holds its start), and the drag goes word by word.</summary>
        public int? AnchorWordEnd;
        /// <summary>The range as drawn and copied — Anchor and Focus moved to word edges when going word by word.</summary>
        public (int Block, int Position) DrawnAnchor;
        public (int Block, int Position) DrawnFocus;
        public bool IsSpanning;
    }

    private static void Attach(ItemsControl body)
    {
        var state = new State();
        States.Add(body, state);

        body.AddHandler(InputElement.PointerPressedEvent, (_, e) => OnPressed(body, state, e), RoutingStrategies.Bubble, handledEventsToo: true);
        body.AddHandler(InputElement.PointerMovedEvent, (_, e) => OnMoved(body, state, e), RoutingStrategies.Bubble, handledEventsToo: true);
        body.AddHandler(InputElement.KeyDownEvent, (_, e) => OnKeyDown(body, state, e), RoutingStrategies.Tunnel);
        body.AddHandler(SelectableTextBlock.CopyingToClipboardEvent, (_, e) =>
        {
            if (state.IsSpanning)
            {
                e.Handled = true;
                CopySpan(body, state);
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        body.AddHandler(InputElement.LostFocusEvent, (_, _) =>
            Dispatcher.UIThread.Post(() => AfterFocusMoved(body, state), DispatcherPriority.Background),
            RoutingStrategies.Bubble, handledEventsToo: true);

        // A row the list recycles for another message starts over.
        body.DataContextChanged += (_, _) => Forget(state);
        body.DetachedFromVisualTree += (_, _) => Forget(state);
    }

    /// <summary>Whether this block is part of a selection running over several blocks — its own copy handling then stands aside.</summary>
    internal static bool IsSpanning(SelectableTextBlock block)
    {
        foreach (var ancestor in block.GetVisualAncestors())
        {
            if (ancestor is ItemsControl body && States.TryGetValue(body, out var state))
            {
                return state.IsSpanning && state.Blocks.Contains(block);
            }
        }
        return false;
    }

    private static void Forget(State state)
    {
        state.Anchor = null;
        state.AnchorWordEnd = null;
        state.IsSpanning = false;
        state.Blocks = [];
    }

    /// <summary>The body's text blocks, top to bottom, leaving out table cells.</summary>
    private static List<SelectableTextBlock> FindBlocks(ItemsControl body) =>
        body.GetVisualDescendants()
            .OfType<SelectableTextBlock>()
            .Where(block => !block.GetVisualAncestors().TakeWhile(a => a != body).Any(a => a is MessageTable))
            .ToList();

    private static string BlockText(SelectableTextBlock block) =>
        (block.Inlines is { Count: > 0 } inlines ? inlines.Text : block.Text) ?? "";

    private static void OnPressed(ItemsControl body, State state, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(body);
        if (!point.Properties.IsLeftButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        // Whatever was selected across blocks goes, as a click anywhere does —
        // except in the pressed block, whose own handler ran first and has
        // already put its caret (or a double click's word) where it belongs.
        var pressed = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<SelectableTextBlock>().FirstOrDefault();
        foreach (var block in state.Blocks)
        {
            if (block != pressed)
            {
                block.SetCurrentValue(SelectableTextBlock.SelectionStartProperty, 0);
                block.SetCurrentValue(SelectableTextBlock.SelectionEndProperty, 0);
            }
        }
        Forget(state);
        state.Blocks = FindBlocks(body);

        var index = pressed is null ? -1 : state.Blocks.IndexOf(pressed);
        // A triple click selects the block, as before, and drags no further.
        if (index < 0 || e.ClickCount > 2)
        {
            state.Anchor = null;
            return;
        }
        // The block's own handler ran first: a single click put its caret at
        // the press, a double click selected the word there.
        var start = Math.Min(pressed!.SelectionStart, pressed.SelectionEnd);
        state.Anchor = (index, start);
        state.Focus = state.Anchor.Value;
        state.AnchorWordEnd = e.ClickCount == 2 ? Math.Max(pressed.SelectionStart, pressed.SelectionEnd) : null;
    }

    private static void OnMoved(ItemsControl body, State state, PointerEventArgs e)
    {
        if (state.Anchor is null
            || e.Pointer.Captured is not SelectableTextBlock captured
            || !state.Blocks.Contains(captured)
            || !e.GetCurrentPoint(body).Properties.IsLeftButtonPressed)
        {
            return;
        }
        state.Focus = Locate(body, state.Blocks, e.GetPosition(body));
        Apply(state);
    }

    /// <summary>
    /// The block and position under a point of the body. Above a block (in
    /// the gap over it, or above the first) is that block's start; below the
    /// last block is its end.
    /// </summary>
    private static (int Block, int Position) Locate(ItemsControl body, List<SelectableTextBlock> blocks, Point point)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.TranslatePoint(default, body) is not { } topLeft)
            {
                continue;
            }
            if (point.Y < topLeft.Y)
            {
                return (i, 0);
            }
            if (point.Y <= topLeft.Y + block.Bounds.Height)
            {
                var local = point - topLeft - new Point(block.Padding.Left, block.Padding.Top);
                var position = block.TextLayout.HitTestPoint(local).TextPosition;
                return (i, Math.Clamp(position, 0, BlockText(block).Length));
            }
        }
        var last = blocks.Count - 1;
        return (last, BlockText(blocks[last]).Length);
    }

    /// <summary>Each block's (start, end) share of the range, in the order the range was drawn, or null for blocks outside it.</summary>
    internal static (int Start, int End)? ShareOf(int block, int length, (int Block, int Position) anchor, (int Block, int Position) focus)
    {
        var forward = (anchor.Block, anchor.Position).CompareTo((focus.Block, focus.Position)) <= 0;
        var first = Math.Min(anchor.Block, focus.Block);
        var last = Math.Max(anchor.Block, focus.Block);
        if (block < first || block > last)
        {
            return null;
        }
        if (first == last)
        {
            return (anchor.Position, focus.Position);
        }
        if (block == anchor.Block)
        {
            return forward ? (anchor.Position, length) : (anchor.Position, 0);
        }
        if (block == focus.Block)
        {
            return forward ? (0, focus.Position) : (length, focus.Position);
        }
        return forward ? (0, length) : (length, 0);
    }

    private static void Apply(State state)
    {
        if (state.Anchor is not { } anchor)
        {
            return;
        }
        var focus = state.Focus;
        state.IsSpanning = anchor.Block != focus.Block;

        if (state.AnchorWordEnd is { } wordEnd)
        {
            // The double-clicked word stays whole, and the far end lands on a
            // word's edge: its end going down, its start going up. Worked out
            // here even inside the double-clicked block: the block's own word
            // dragging starts from a selection this may have changed since.
            var text = BlockText(state.Blocks[focus.Block]);
            var forward = focus.Block != anchor.Block ? focus.Block > anchor.Block : focus.Position >= anchor.Position;
            focus = forward
                ? (focus.Block, Math.Max(WordEnd(text, focus.Position), focus.Block == anchor.Block ? wordEnd : 0))
                : (focus.Block, WordStart(text, focus.Position));
            anchor = (anchor.Block, forward ? anchor.Position : wordEnd);
        }

        state.DrawnAnchor = anchor;
        state.DrawnFocus = focus;
        for (var i = 0; i < state.Blocks.Count; i++)
        {
            var block = state.Blocks[i];
            var share = ShareOf(i, BlockText(block).Length, anchor, focus);
            var (start, end) = share ?? (0, 0);
            block.SetCurrentValue(SelectableTextBlock.SelectionStartProperty, start);
            block.SetCurrentValue(SelectableTextBlock.SelectionEndProperty, end);
        }
    }

    /// <summary>Letters, digits and the underscore make up a word; anything else ends one.</summary>
    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Where the word at a position ends — past it, when the position is in
    /// or at the start of one. On a space it stays put; on a mark (a comma, a
    /// bracket) it takes that one character.
    /// </summary>
    internal static int WordEnd(string text, int position)
    {
        position = Math.Clamp(position, 0, text.Length);
        var end = position;
        while (end < text.Length && IsWordChar(text[end]))
        {
            end++;
        }
        if (end == position && end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }
        return end;
    }

    /// <summary>Where the word at a position starts — the mirror of WordEnd.</summary>
    internal static int WordStart(string text, int position)
    {
        position = Math.Clamp(position, 0, text.Length);
        var start = position;
        while (start > 0 && IsWordChar(text[start - 1]))
        {
            start--;
        }
        if (start == position && start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }
        return start;
    }

    private static void ClearAll(State state)
    {
        foreach (var block in state.Blocks)
        {
            block.SetCurrentValue(SelectableTextBlock.SelectionStartProperty, 0);
            block.SetCurrentValue(SelectableTextBlock.SelectionEndProperty, 0);
        }
        Forget(state);
    }

    /// <summary>
    /// The focused block clears its own selection when it loses focus — to a
    /// right click on another block, for one, whose menu should still copy
    /// the whole range. So the range is drawn again while focus stays in the
    /// message or went to a menu, and dropped when it went anywhere else.
    /// </summary>
    private static void AfterFocusMoved(ItemsControl body, State state)
    {
        if (!state.IsSpanning)
        {
            return;
        }
        var focused = TopLevel.GetTopLevel(body)?.FocusManager?.GetFocusedElement() as Visual;
        var stillHere = focused is not null
            && (body.IsVisualAncestorOf(focused)
                || TopLevel.GetTopLevel(focused) is PopupRoot
                || focused.GetSelfAndVisualAncestors().Any(a => a is MenuFlyoutPresenter or ContextMenu));
        if (stillHere)
        {
            Apply(state);
        }
        else
        {
            ClearAll(state);
        }
    }

    private static void OnKeyDown(ItemsControl body, State state, KeyEventArgs e)
    {
        if (Application.Current?.PlatformSettings?.HotkeyConfiguration is not { } keymap)
        {
            return;
        }
        if (state.IsSpanning && keymap.Copy.Any(g => g.Matches(e)))
        {
            e.Handled = true;
            CopySpan(body, state);
        }
        else if (keymap.SelectAll.Any(g => g.Matches(e)))
        {
            state.Blocks = FindBlocks(body);
            if (state.Blocks.Count < 2)
            {
                return;
            }
            e.Handled = true;
            var last = state.Blocks.Count - 1;
            state.AnchorWordEnd = null;
            state.Anchor = (0, 0);
            state.Focus = (last, BlockText(state.Blocks[last]).Length);
            Apply(state);
        }
    }

    /// <summary>One block's selected text, and whether it is a list item (they follow each other without a blank line).</summary>
    internal readonly record struct Piece(string Text, string Html, bool HasLink, bool IsListItem);

    /// <summary>
    /// The pieces as one text: a line break between list items, a blank line
    /// between any other blocks, as they read on screen.
    /// </summary>
    internal static (string Text, string Html, bool HasLink) Join(IReadOnlyList<Piece> pieces)
    {
        var text = new StringBuilder();
        var html = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (i > 0)
            {
                var tight = pieces[i - 1].IsListItem && pieces[i].IsListItem;
                text.Append(tight ? "\n" : "\n\n");
                html.Append(tight ? "<br>" : "<br><br>");
            }
            text.Append(pieces[i].Text);
            html.Append(pieces[i].Html);
        }
        return (text.ToString(), html.ToString(), pieces.Any(p => p.HasLink));
    }

    private static async void CopySpan(ItemsControl body, State state)
    {
        if (state.Anchor is null || TopLevel.GetTopLevel(body)?.Clipboard is not { } clipboard)
        {
            return;
        }
        var anchor = state.DrawnAnchor;
        var focus = state.DrawnFocus;

        var pieces = new List<Piece>();
        for (var i = 0; i < state.Blocks.Count; i++)
        {
            var block = state.Blocks[i];
            var whole = BlockText(block);
            if (ShareOf(i, whole.Length, anchor, focus) is not { } share)
            {
                continue;
            }
            var start = Math.Clamp(Math.Min(share.Start, share.End), 0, whole.Length);
            var end = Math.Clamp(Math.Max(share.Start, share.End), 0, whole.Length);

            var (text, html, hasLink) = block is MessageInlineText { Segments: { } segments }
                ? LinkAwareCopy.Extract(segments, start, end)
                : (whole[start..end], WebUtility.HtmlEncode(whole[start..end]).Replace("\n", "<br>"), false);

            var isListItem = block.DataContext is ListItemBlock;
            if (block.DataContext is ListItemBlock { Marker: var marker } && start == 0)
            {
                text = marker + " " + text;
                html = WebUtility.HtmlEncode(marker) + " " + html;
            }
            pieces.Add(new Piece(text, html, hasLink, isListItem));
        }

        var joined = Join(pieces);
        try
        {
            if (joined.HasLink)
            {
                await LinkAwareCopy.CopyAsync(clipboard, joined.Text, joined.Html);
            }
            else
            {
                await clipboard.SetTextAsync(joined.Text);
            }
        }
        catch
        {
            // The clipboard can be briefly held by another app; not worth an error banner.
        }
    }
}
