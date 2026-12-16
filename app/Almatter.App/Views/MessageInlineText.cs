using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Almatter.App.Localization;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.Views;

/// <summary>
/// One block of message text drawn as a single run of formatted text, so a
/// bold word or a link in the middle of a sentence wraps with the sentence.
///
/// This replaces a WrapPanel holding one control per segment, which could
/// only break between segments: with a long sentence either side of a bold
/// word, the word ended up alone on its own row. One control per block is
/// also fewer controls per visible message than that was.
///
/// Links are ordinary accent-coloured text (no underline), found under the pointer by hit-testing
/// the laid-out text, which keeps them selectable along with the sentence.
/// </summary>
public sealed class MessageInlineText : SelectableTextBlock
{
    public static readonly StyledProperty<IReadOnlyList<MessageTextSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<MessageInlineText, IReadOnlyList<MessageTextSegment>?>(nameof(Segments));

    /// <summary>Run with the URL of a clicked link.</summary>
    public static readonly StyledProperty<ICommand?> LinkCommandProperty =
        AvaloniaProperty.Register<MessageInlineText, ICommand?>(nameof(LinkCommand));

    /// <summary>The user's message text size; the drawn size is this times FontScale.</summary>
    public static readonly StyledProperty<double> BaseFontSizeProperty =
        AvaloniaProperty.Register<MessageInlineText, double>(nameof(BaseFontSize), 15.5);

    public static readonly StyledProperty<double> FontScaleProperty =
        AvaloniaProperty.Register<MessageInlineText, double>(nameof(FontScale), 1.0);

    /// <summary>
    /// Code is drawn in the first of these the machine has. Cascadia Mono and
    /// Consolas ship with Windows, Menlo with macOS, DejaVu Sans Mono and
    /// Liberation Mono with most Linux desktops.
    /// </summary>
    public static readonly FontFamily MonospaceFont = new("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, Courier New");

    /// <summary>
    /// How tall a custom emoji's picture is, as a multiple of the font size.
    /// As tall as a line and no taller, so a line holding one is no higher
    /// than its neighbours.
    /// </summary>
    public const double EmojiScale = 1.45;

    /// <summary>
    /// The font size a standard emoji is set in, as a multiple of the text's.
    /// Smaller than EmojiScale for the same size on screen: a glyph fills
    /// its font size and a little more, a picture exactly its height.
    /// </summary>
    private const double EmojiGlyphScale = 1.3;

    /// <summary>
    /// Line height as a multiple of the font size — close to the official
    /// client's 20px lines for 14px text.
    /// </summary>
    public const double LineHeightRatio = 1.45;

    private readonly List<LinkRange> _links = [];
    private readonly List<Image> _emojiImages = [];
    private readonly List<Run> _emojiRuns = [];
    private readonly List<CustomEmojiSegment> _pendingEmoji = [];
    private IBrush? _accentBrush;
    private IBrush? _codeBackgroundBrush;
    private string? _pressedLink;
    private bool _showingHandCursor;

    public MessageInlineText()
    {
        TextWrapping = TextWrapping.Wrap;
        FontSize = BaseFontSize * FontScale;
        LineHeight = FontSize * LineHeightRatio;

        // Rebuilt when the theme swaps these, since a Run can't hold a
        // DynamicResource of its own.
        this.GetResourceObservable("AccentTextBrush").Subscribe(new ResourceObserver(value =>
        {
            if (!ReferenceEquals(value, _accentBrush))
            {
                _accentBrush = value as IBrush;
                Rebuild();
            }
        }));
        this.GetResourceObservable("BgPanelBrush").Subscribe(new ResourceObserver(value =>
        {
            if (!ReferenceEquals(value, _codeBackgroundBrush))
            {
                _codeBackgroundBrush = value as IBrush;
                Rebuild();
            }
        }));

        AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Bubble);
        AddHandler(CopyingToClipboardEvent, OnCopyingToClipboard, RoutingStrategies.Bubble);
    }

    /// <summary>
    /// Ctrl+C and the menu's "Copier": when the selection holds a link, the
    /// clipboard gets HTML with that link as well as the plain text (see
    /// LinkAwareCopy). Without a link, the usual plain copy goes ahead.
    /// </summary>
    private async void OnCopyingToClipboard(object? sender, RoutedEventArgs e)
    {
        // A selection running on into the message's other blocks is copied
        // whole by MessageSelection, further up.
        if (MessageSelection.IsSpanning(this))
        {
            return;
        }
        if (Segments is not { } segments
            || LinkAwareCopy.Build(segments, SelectionStart, SelectionEnd) is not { } copied
            || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }
        e.Handled = true;
        try
        {
            await LinkAwareCopy.CopyAsync(clipboard, copied.Text, copied.Html);
        }
        catch
        {
            // The clipboard can be briefly held by another app; fall back to the plain text.
            try
            {
                await clipboard.SetTextAsync(copied.Text);
            }
            catch
            {
                // Not worth an error banner just for a failed copy.
            }
        }
    }

    /// <summary>Picks up SelectableTextBlock's theme — selection colors, the I-beam cursor, the copy menu.</summary>
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public IReadOnlyList<MessageTextSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public ICommand? LinkCommand
    {
        get => GetValue(LinkCommandProperty);
        set => SetValue(LinkCommandProperty, value);
    }

    public double BaseFontSize
    {
        get => GetValue(BaseFontSizeProperty);
        set => SetValue(BaseFontSizeProperty, value);
    }

    public double FontScale
    {
        get => GetValue(FontScaleProperty);
        set => SetValue(FontScaleProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SegmentsProperty)
        {
            Rebuild();
        }
        else if (change.Property == BaseFontSizeProperty || change.Property == FontScaleProperty)
        {
            FontSize = BaseFontSize * FontScale;
        }
        else if (change.Property == FontSizeProperty)
        {
            LineHeight = FontSize * LineHeightRatio;
            FitEmojiImages();
            foreach (var run in _emojiRuns)
            {
                run.FontSize = FontSize * EmojiGlyphScale;
            }
        }
        else if (change.Property == FontFamilyProperty)
        {
            FitEmojiImages();
        }
    }

    private void FitEmojiImages()
    {
        if (_emojiImages.Count == 0)
        {
            return;
        }
        var margin = EmojiImageMargin();
        foreach (var image in _emojiImages)
        {
            image.Height = FontSize * EmojiScale;
            image.Margin = margin;
        }
    }

    /// <summary>
    /// Lets a custom emoji's picture fill its line, top to bottom, without
    /// pushing the text down.
    ///
    /// Avalonia counts an embedded picture's whole height above the line's
    /// baseline, whatever BaselineAlignment says, and with a fixed LineHeight
    /// the line can't grow to make room: the baseline slid down past the
    /// bottom of the line and the bottom of the letters (g, p, parentheses)
    /// was cut off. So the picture's layout box is kept a pixel shorter than
    /// the font's own ascent, and negative margins let the picture spill out
    /// of that box to span the whole line. Measured on the font in use, so it
    /// holds for each of the app's fonts and sizes.
    /// </summary>
    private Thickness EmojiImageMargin()
    {
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight);
        using var natural = new TextLayout("x", typeface, FontSize, null);
        using var stretched = new TextLayout("x", typeface, FontSize, null, lineHeight: LineHeight);
        // A pixel to spare: layout rounds the box's height up.
        var box = Math.Max(0, Math.Floor(natural.TextLines[0].Baseline) - 1);
        var top = stretched.TextLines[0].Baseline - box;
        return new Thickness(1, -top, 1, -(FontSize * EmojiScale - top - box));
    }

    private void Rebuild()
    {
        foreach (var pending in _pendingEmoji)
        {
            pending.PropertyChanged -= OnEmojiImageArrived;
        }
        _pendingEmoji.Clear();
        _links.Clear();
        _emojiImages.Clear();
        _emojiRuns.Clear();
        _pressedLink = null;

        var inlines = new InlineCollection();
        var position = 0;
        Thickness? imageMargin = null;

        foreach (var segment in Segments ?? [])
        {
            if (segment is CustomEmojiSegment { Image: { } bitmap })
            {
                var image = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    Height = FontSize * EmojiScale,
                    Margin = imageMargin ??= EmojiImageMargin(),
                };
                _emojiImages.Add(image);
                inlines.Add(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center });
                // An embedded control takes up one character position in the laid-out text.
                position += 1;
                continue;
            }

            if (segment is CustomEmojiSegment emoji)
            {
                // Shown as its shortcode until the picture lands, then redrawn.
                emoji.PropertyChanged += OnEmojiImageArrived;
                _pendingEmoji.Add(emoji);
            }

            if (segment is LinkSegment link)
            {
                _links.Add(new LinkRange(position, position + segment.Text.Length, link.LinkUrl, segment.Text));
            }

            // Code keeps its emoji at the size of its letters, like everything else in it.
            if (segment.Style.HasFlag(TextStyle.Code))
            {
                inlines.Add(StyledRun(segment, segment.Text));
            }
            else
            {
                AddWithLargerEmoji(inlines, segment);
            }
            position += segment.Text.Length;
        }

        Inlines = inlines;
    }

    /// <summary>
    /// Adds a segment's text with each standard emoji in a run of its own,
    /// set larger than the letters. The pieces add up to the same characters
    /// in the same order, so positions in the laid-out text — what links and
    /// the selection are found by — don't move.
    /// </summary>
    private void AddWithLargerEmoji(InlineCollection inlines, MessageTextSegment segment)
    {
        var text = segment.Text;
        var start = 0;
        while (start < text.Length)
        {
            var emojiStart = EmojiGlyphs.NextStart(text, start);
            if (emojiStart > start)
            {
                inlines.Add(StyledRun(segment, text[start..emojiStart]));
            }
            if (emojiStart == text.Length)
            {
                break;
            }

            var length = EmojiGlyphs.LengthAt(text, emojiStart);
            var emoji = StyledRun(segment, text.Substring(emojiStart, length));
            emoji.FontSize = FontSize * EmojiGlyphScale;
            _emojiRuns.Add(emoji);
            inlines.Add(emoji);
            start = emojiStart + length;
        }
    }

    private Run StyledRun(MessageTextSegment segment, string text)
    {
        var run = new Run(text);
        var decorations = new TextDecorationCollection();

        switch (segment)
        {
            case LinkSegment:
                run.Foreground = _accentBrush;
                break;
            case MentionSegment:
                run.Foreground = _accentBrush;
                run.FontWeight = FontWeight.SemiBold;
                break;
        }

        // A link keeps its normal weight inside **bold**: the accent colour
        // already makes it stand out, and a bold link reads as heavy.
        if (segment.Style.HasFlag(TextStyle.Bold) && segment is not LinkSegment)
        {
            run.FontWeight = FontWeight.Bold;
        }
        if (segment.Style.HasFlag(TextStyle.Italic))
        {
            run.FontStyle = FontStyle.Italic;
        }
        if (segment.Style.HasFlag(TextStyle.Strikethrough))
        {
            decorations.AddRange(Avalonia.Media.TextDecorations.Strikethrough);
        }
        if (segment.Style.HasFlag(TextStyle.Code))
        {
            run.FontFamily = MonospaceFont;
            run.Background = _codeBackgroundBrush;
        }
        if (decorations.Count > 0)
        {
            run.TextDecorations = decorations;
        }

        return run;
    }

    /// <summary>
    /// The segments outlive this control (they belong to the message), so a
    /// control scrolled out of the list mustn't stay subscribed to them —
    /// that would keep it alive until some emoji finished downloading.
    /// </summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var pending in _pendingEmoji)
        {
            pending.PropertyChanged -= OnEmojiImageArrived;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_pendingEmoji.Exists(pending => pending.Image is not null))
        {
            // A picture arrived while this was off screen.
            Rebuild();
            return;
        }
        foreach (var pending in _pendingEmoji)
        {
            pending.PropertyChanged -= OnEmojiImageArrived;
            pending.PropertyChanged += OnEmojiImageArrived;
        }
    }

    private void OnEmojiImageArrived(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CustomEmojiSegment.Image))
        {
            Rebuild();
        }
    }

    private string? LinkAt(Point point) => LinkRangeAt(point)?.Url;

    /// <summary>Whether a point, in this control's coordinates, falls on a link — whose click is the link's, not the message's.</summary>
    public bool IsOverLink(Point point) => LinkRangeAt(point) is not null;

    private LinkRange? LinkRangeAt(Point point)
    {
        if (_links.Count == 0)
        {
            return null;
        }

        // Checked against the boxes each link is drawn in, not with
        // HitTestPoint: its IsInside is false on every line after the first,
        // which left anything a paragraph had wrapped onto a later line —
        // including the end of a long URL — unclickable.
        var local = new Point(point.X - Padding.Left, point.Y - Padding.Top);
        foreach (var link in _links)
        {
            foreach (var box in TextLayout.HitTestTextRange(link.Start, link.End - link.Start))
            {
                if (box.Contains(local))
                {
                    return link;
                }
            }
        }
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        // A double click selects a word, even inside a link; only a single click follows it.
        _pressedLink = point.Properties.IsLeftButtonPressed && e.ClickCount == 1 ? LinkAt(point.Position) : null;
        base.OnPointerPressed(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        var url = _pressedLink;
        _pressedLink = null;
        if (url is null || e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }
        // Dragging across a link to select it isn't a click on it.
        if (SelectionStart != SelectionEnd || LinkAt(e.GetPosition(this)) != url)
        {
            return;
        }
        if (LinkCommand?.CanExecute(url) == true)
        {
            LinkCommand.Execute(url);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var link = LinkRangeAt(e.GetPosition(this));
        SetHandCursor(link is not null);
        ShowLinkAddress(link);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHandCursor(false);
        ShowLinkAddress(null);
    }

    private string? _addressShownFor;

    /// <summary>
    /// The address a link really leads to, next to the pointer as soon as it
    /// is over the link — what a browser shows in its status bar. A link's
    /// text is whatever its author typed: "[impots.gouv.fr](https://ailleurs…)"
    /// read as the tax office's site, and nothing on screen said otherwise
    /// before the click.
    /// </summary>
    private void ShowLinkAddress(LinkRange? link)
    {
        if (link?.Url == _addressShownFor)
        {
            return;
        }
        _addressShownFor = link?.Url;
        if (link is { } shown)
        {
            ToolTip.SetTip(this, LinkAddressTip(shown.Label, shown.Url));
            ToolTip.SetIsOpen(this, true);
        }
        else
        {
            ToolTip.SetIsOpen(this, false);
            ClearValue(ToolTip.TipProperty);
        }
    }

    /// <summary>Longer than this, an address is cut — its start, the site, is what matters.</summary>
    private const int MaxShownAddressLength = 200;

    internal static string LinkAddressTip(string label, string url)
    {
        var address = url.Length <= MaxShownAddressLength ? url : url[..(MaxShownAddressLength - 1)] + "…";
        return LabelNamesAnotherSite(label, url) ? Loc.S.LinkLeadsElsewhere + "\n" + address : address;
    }

    /// <summary>
    /// Endings that make a link's text read as a web address. A heuristic for a
    /// warning, not a rule: without such a list "rapport.pdf" or "index.html"
    /// would read as sites too.
    /// </summary>
    private static readonly HashSet<string> AddressEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "net", "org", "info", "biz", "fr", "be", "ch", "lu", "ca", "eu", "de", "uk", "es", "it", "nl",
        "io", "co", "app", "dev", "ai", "me", "tv", "ly", "gl", "gouv", "edu", "gov", "int",
    };

    /// <summary>
    /// Whether a link's text reads as an address on another site than the one
    /// the link leads to. A subdomain of the site written ("docs.example.com"
    /// for "example.com") is the same site.
    /// </summary>
    internal static bool LabelNamesAnotherSite(string label, string url)
    {
        var text = label.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace) || !text.Contains('.'))
        {
            return false;
        }
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var written)
            || !Uri.TryCreate(url, UriKind.Absolute, out var real)
            || written.HostNameType != UriHostNameType.Dns && written.HostNameType != UriHostNameType.IPv4)
        {
            return false;
        }

        var writtenHost = WithoutWww(written.IdnHost);
        if (written.HostNameType == UriHostNameType.Dns && !AddressEndings.Contains(writtenHost[(writtenHost.LastIndexOf('.') + 1)..]))
        {
            return false;
        }
        var realHost = WithoutWww(real.IdnHost);
        return !(realHost == writtenHost || realHost.EndsWith("." + writtenHost, StringComparison.Ordinal));
    }

    private static string WithoutWww(string host) =>
        (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host).ToLowerInvariant();

    private void SetHandCursor(bool hand)
    {
        if (hand == _showingHandCursor)
        {
            return;
        }
        _showingHandCursor = hand;
        if (hand)
        {
            Cursor = new Cursor(StandardCursorType.Hand);
        }
        else
        {
            // Back to whatever the theme gives selectable text.
            ClearValue(CursorProperty);
        }
    }

    /// <summary>A right click on a link offers to copy it; anywhere else, the usual menu.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (!e.TryGetPosition(this, out var point) || LinkAt(point) is not { } url)
        {
            return;
        }

        e.Handled = true;
        var copy = new MenuItem { Header = Loc.S.CopyLink };
        copy.Click += async (_, _) =>
        {
            // The window's clipboard rather than the menu's: the menu lives in
            // a popup, which is a separate top level that may not offer one.
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            {
                return;
            }
            try
            {
                await clipboard.SetTextAsync(url);
            }
            catch
            {
                // Not worth an error banner just for a failed copy.
            }
        };
        var menu = new MenuFlyout();
        menu.Items.Add(copy);
        menu.ShowAt(this, showAtPointer: true);
    }

    private readonly record struct LinkRange(int Start, int End, string Url, string Label);

    private sealed class ResourceObserver(Action<object?> onNext) : IObserver<object?>
    {
        public void OnNext(object? value) => onNext(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
