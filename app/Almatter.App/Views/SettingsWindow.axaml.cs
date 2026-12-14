using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Almatter.App.ViewModels;

namespace Almatter.App.Views;

/// <summary>
/// The settings, in a window of their own: it can be moved aside to watch
/// a change land on the conversation behind it, and stays open until it is
/// closed. Owned by the main window, so it stays above it, minimises with
/// it and goes when it goes.
/// </summary>
public partial class SettingsWindow : Window
{
    // Remembered for the session only: reopening the window lands on the
    // page that was last looked at.
    private static int _lastPage;

    private readonly Control[] _pages;
    private readonly Button[] _navButtons;
    private readonly MainViewModel? _vm;

    /// <summary>Only for the XAML previewer.</summary>
    public SettingsWindow()
    {
        InitializeComponent();
        _pages = [PageAppearance, PageText, PageMessages, PageSound, PageGeneral, PageProfile];
        _navButtons = [NavAppearance, NavText, NavMessages, NavSound, NavGeneral, NavProfile];
        ShowPage(_lastPage);
    }

    /// <summary>Room left under the tallest page, for a line that only appears later (an update check's answer, a save's outcome).</summary>
    private const double FitHeadroom = 24;

    /// <summary>Set once the user drags the window's edge: only then is its size worth remembering.</summary>
    private bool _resizedByUser;

    /// <param name="available">The working area of the screen the window opens on, in the window's units: the window never opens bigger than it.</param>
    public SettingsWindow(MainViewModel vm, Size? available = null) : this()
    {
        _vm = vm;
        DataContext = vm;
        ThemeResources.Apply(this, vm.Settings);
        Icon = Services.AppIcon.ForWindows(vm.Settings.AppIconTint);

        // A size the user chose by hand wins; until there is one, the window
        // is as tall as its tallest page, so none of them needs a scroll bar.
        var (savedWidth, savedHeight) = (vm.Settings.SettingsWindowWidth, vm.Settings.SettingsWindowHeight);
        var size = double.IsFinite(savedWidth) && double.IsFinite(savedHeight) && savedWidth > 0 && savedHeight > 0
            ? new Size(savedWidth, savedHeight)
            : SizeToFitPages();
        if (available is { } screen)
        {
            size = new Size(Math.Min(size.Width, screen.Width), Math.Min(size.Height, screen.Height));
        }
        Width = Math.Max(size.Width, MinWidth);
        Height = Math.Max(size.Height, MinHeight);

        Resized += (_, e) =>
        {
            if (e.Reason == WindowResizeReason.User)
            {
                _resizedByUser = true;
            }
        };
        Closing += (_, _) =>
        {
            if (_resizedByUser && WindowState == WindowState.Normal)
            {
                vm.Settings.SettingsWindowWidth = Width;
                vm.Settings.SettingsWindowHeight = Height;
            }
        };

        // Unhooked on Closed: the view model outlives this window, and a
        // handler left on it would keep every closed settings window alive.
        vm.ThemeResourcesChanged += OnThemeResourcesChanged;
        Opened += (_, _) => MainWindow.ApplyTitleBarTheme(this);
        Closed += (_, _) => vm.ThemeResourcesChanged -= OnThemeResourcesChanged;
    }

    /// <summary>
    /// The size at which every page shows whole: the pages column at its full
    /// width, and the height of the tallest page laid out at that width. Each
    /// page is measured as it is now — in the current language, with the
    /// current theme's settings — which is why this runs at every opening.
    /// </summary>
    private Size SizeToFitPages()
    {
        var pageWidth = PagesPanel.MaxWidth;
        var margin = PagesPanel.Margin;
        var tallest = 0.0;
        foreach (var page in _pages)
        {
            // A hidden control measures as nothing: shown for the measuring only.
            var wasVisible = page.IsVisible;
            page.IsVisible = true;
            page.Measure(new Size(pageWidth, double.PositiveInfinity));
            tallest = Math.Max(tallest, page.DesiredSize.Height);
            page.IsVisible = wasVisible;
        }
        return new Size(
            LayoutGrid.ColumnDefinitions[0].Width.Value + margin.Left + pageWidth + margin.Right,
            margin.Top + tallest + margin.Bottom + FitHeadroom);
    }

    private void OnThemeResourcesChanged(object? sender, EventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        ThemeResources.Apply(this, _vm.Settings);
        MainWindow.ApplyTitleBarTheme(this);
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var page))
        {
            ShowPage(page);
        }
    }

    private void ShowPage(int page)
    {
        page = Math.Clamp(page, 0, _pages.Length - 1);
        _lastPage = page;
        for (var i = 0; i < _pages.Length; i++)
        {
            _pages[i].IsVisible = i == page;
            _navButtons[i].Classes.Set("selected", i == page);
        }

        // The theme menu belongs to the Apparence page.
        if (_vm is not null && page != 0)
        {
            _vm.IsThemeMenuOpen = false;
        }
        if (_vm is not null && _pages[page] != PageSound)
        {
            _vm.IsSoundMenuOpen = false;
        }

        // The names live on the server and may have changed elsewhere.
        if (_vm is not null && _pages[page] == PageProfile)
        {
            _ = _vm.LoadProfileAsync();
        }

        PageScroller.Offset = default;
    }
}
