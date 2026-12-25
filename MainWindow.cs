using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinPub;

/// <summary>A screen. Leaving it cancels its requests.</summary>
class Page(FrameworkElement view)
{
    public FrameworkElement View { get; } = view;
    public UIElement? Focused { get; set; }
    /// <summary>What got the focus by itself, for want of anything better at the time.</summary>
    public UIElement? Default { get; set; }
    /// <summary>Flips "watched" for the control with this Uid. Null where there is nothing to mark.</summary>
    public Action<string>? Mark { get; set; }
    /// <summary>Called when the user comes back to this page from a deeper one.</summary>
    public Action? Returned { get; set; }
    public CancellationTokenSource Closed { get; } = new();
}

/// <summary>The shell: sections on the left, a stack of pages, focus, gamepad and messages.</summary>
public partial class MainWindow : Window
{
    readonly State state;
    readonly Api api;
    readonly Stack<Page> pages = new();
    readonly StackPanel nav = new() { Margin = new(16, 24, 16, 16) };
    readonly Border side;
    readonly ContentControl host = new() { Focusable = false };
    readonly TextBlock hint = new() { FontSize = 16, Margin = new(32, 8, 32, 12) };
    readonly TextBlock toastText = new() { FontSize = 19 };
    readonly Border toast;
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly Gamepad gamepad = new();

    Button? section;

    public MainWindow(State state, Api api)
    {
        (this.state, this.api) = (state, api);
        Title = "WinPub";
        (Width, Height, MinWidth, MinHeight) = (1280, 800, 900, 600);
        WindowState = WindowState.Maximized;
        Background = Brush("Back");
        Foreground = Brush("Text");
        FontFamily = new("Segoe UI Variable Text, Segoe UI");
        FontSize = 18;
        UseLayoutRounding = true;

        hint.Foreground = Brush("Muted");
        side = new() { Background = Brush("Side"), Width = 236, Child = nav };
        toast = new()
        {
            Child = toastText, Background = Brush("Surface"), CornerRadius = new(12), Padding = new(22, 14, 22, 14), MaxWidth = 760,
            Margin = new(0, 0, 0, 56), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
        };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(toastText, System.Windows.Automation.AutomationLiveSetting.Assertive);
        toastTimer.Tick += (_, _) => { toast.Visibility = Visibility.Collapsed; toastTimer.Stop(); };

        var main = new DockPanel();
        DockPanel.SetDock(hint, Dock.Bottom);
        main.Children.Add(hint);
        main.Children.Add(host);
        var root = new DockPanel();
        DockPanel.SetDock(side, Dock.Left);
        root.Children.Add(side);
        root.Children.Add(main);
        Content = new Grid { Children = { root, toast } };
        SizeChanged += (_, _) => ((Grid)Content).LayoutTransform = new ScaleTransform(Zoom, Zoom);

        AddSection("Поиск", SearchPage);
        AddSection("Продолжить", WatchingPage);
        AddSection("Фильмы", () => CatalogPage("movie"));
        AddSection("Сериалы", () => CatalogPage("serial"));
        AddSection("Документальные", () => CatalogPage("documovie"));
        AddSection("Докусериалы", () => CatalogPage("docuserial"));
        AddSection("ТВ-шоу", () => CatalogPage("tvshow"));
        AddSection("Концерты", () => CatalogPage("concert"));
        AddSection("Закладки", BookmarksPage);
        AddSection("Настройки", SettingsPage);

        PreviewKeyDown += OnKey;
        gamepad.Pressed += OnPad;
        gamepad.Released += OnPadReleased;
        hold.Tick += (_, _) => AddHeld();
        exit.Tick += (_, _) =>
        {
            exit.Stop();
            Close();
        };
        gamepad.Changed += ShowHint;
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
            SetFullscreen(state.Fullscreen);
        };
        Loaded += (_, _) => { Activate(); Start(); CheckForUpdate(); };
        Closing += OnClosing;
        ShowHint();
    }

    /// <summary>The layout is drawn for 1440 units across and grows with the screen, so a TV is readable from a sofa.</summary>
    double Zoom => Math.Clamp(ActualWidth / 1440, 1, 4);

    void Start()
    {
        gamepad.Start();
#if UITEST
        RunUiTest();
#endif
        if (state.Refresh == null)
        {
            ShowActivation();
            return;
        }
        ShowHome();
        Run(api.SendPositions);
        if (DateTime.UtcNow - state.DeviceChecked > TimeSpan.FromDays(7)) Run(() => api.SetUpDevice());
        Run(() => Task.Run(api.CleanCache));
    }

    void ShowHome()
    {
        side.Visibility = Visibility.Visible;
        Click((Button)nav.Children[1]);
    }

    // ---- pages ----

    void AddSection(string title, Func<Page> create)
    {
        var button = new Button { Content = title, HorizontalContentAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, Margin = new(0, 0, 0, 4) };
        button.Click += (_, _) =>
        {
            section?.ClearValue(TagProperty);
            (section = button).Tag = "on";
            while (pages.Count > 0) pages.Pop().Closed.Cancel();
            Push(create());
        };
        // A local transparent background would beat the style's "on" colour.
        button.Style = new Style(typeof(Button), (Style)FindResource(typeof(Button)))
        {
            Setters = { new Setter(BackgroundProperty, Brushes.Transparent) },
            Triggers = { new Trigger { Property = TagProperty, Value = "on", Setters = { new Setter(BackgroundProperty, Brush("Accent")) } } },
        };
        button.ClearValue(BackgroundProperty);
        nav.Children.Add(button);
    }

    void Push(Page page)
    {
        if (pages.TryPeek(out var old)) old.Focused = Keyboard.FocusedElement as UIElement;
        pages.Push(page);
        host.Content = page.View;
        FocusPage();
    }

    /// <summary>Swaps the top page, for example after its data changed.</summary>
    void Replace(Page page)
    {
        if (pages.TryPop(out var old)) old.Closed.Cancel();
        pages.Push(page);
        host.Content = page.View;
        FocusPage();
    }

    void GoBack()
    {
        if (pages.Count < 2)
        {
            if (side.IsVisible) section?.Focus();
            return;
        }
        pages.Pop().Closed.Cancel();
        host.Content = pages.Peek().View;
        FocusPage();
        pages.Peek().Returned?.Invoke();
    }

    bool IsOpen(Page page) => pages.TryPeek(out var top) && top == page;

    // ---- focus ----

    /// <summary>Once the page is laid out, focuses what was focused on it before, else its first control.</summary>
    void FocusPage() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        ShowHint();
        if (!pages.TryPeek(out var page)) return;
        if (page.Focused is { IsVisible: true } last && last.Focus()) return;
        // Cards are the point of a list; the tabs above them are one press away.
        var first = Find<Button>(page.View).FirstOrDefault(b => b.DataContext is Card) ?? Find<Button>(page.View).FirstOrDefault(b => b.IsVisible && b.IsEnabled);
        first?.Focus();
        page.Default = first;
    });

    /// <summary>Focuses a page whose content has just arrived, unless the user went elsewhere meanwhile.</summary>
    void FocusArrived(Page page)
    {
        if (IsOpen(page) && (Keyboard.FocusedElement is not UIElement now || now == this || now == section || now == page.Default && page.Default is Button { DataContext: not Card })) FocusPage();
    }

    void Move(FocusNavigationDirection direction)
    {
        if (Keyboard.FocusedElement is not FrameworkElement from || from == this)
        {
            FocusPage();
            return;
        }
        var inNav = nav.IsAncestorOf(from);
        if (inNav && direction == FocusNavigationDirection.Right)
        {
            FocusPage();
            return;
        }
        if (direction == FocusNavigationDirection.Up && ScrollOf(from) is { VerticalOffset: > 0 } above && IsTopmost(from, above))
        {
            above.ScrollToTop();
            return;
        }
        if (from.PredictFocus(direction) is not FrameworkElement to)
        {
            // Nothing left to focus, but there may be more text to read.
            if (direction == FocusNavigationDirection.Down) ScrollOf(from)?.PageDown();
            if (direction == FocusNavigationDirection.Up) ScrollOf(from)?.PageUp();
            return;
        }
        if (nav.IsAncestorOf(to) != inNav)
        {
            if (direction != FocusNavigationDirection.Left) return;
            pages.Peek().Focused = from;
            to = section ?? to;
        }
        to.Focus();
        // Above the topmost button there is still a title to see.
        if (direction == FocusNavigationDirection.Up && ScrollOf(to) is { } scroll && IsTopmost(to, scroll)) scroll.ScrollToTop();
        // Cards ask for a little air, so that the next row peeks out.
        else to.BringIntoView(new Rect(0, -24, to.ActualWidth, to.ActualHeight + 48));
    }

    static bool IsTopmost(FrameworkElement element, ScrollViewer scroll)
    {
        var top = element.TranslatePoint(new(), scroll).Y;
        return !Find<Button>(scroll).Any(b => b.IsVisible && b.TranslatePoint(new(0, b.ActualHeight), scroll).Y <= top);
    }

    static ScrollViewer? ScrollOf(DependencyObject? element)
    {
        while (element is not (null or ScrollViewer)) element = VisualTreeHelper.GetParent(element);
        return element as ScrollViewer;
    }

    static void Click(Button button)
    {
        if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    // ---- keyboard and gamepad ----

    void OnKey(object sender, KeyEventArgs e)
    {
        var text = Keyboard.FocusedElement as TextBox;
        switch (e.Key)
        {
            case Key.Up: Move(FocusNavigationDirection.Up); break;
            case Key.Down: Move(FocusNavigationDirection.Down); break;
            case Key.Left when text == null || text.CaretIndex == 0: Move(FocusNavigationDirection.Left); break;
            case Key.Right when text == null || text.CaretIndex == text.Text.Length: Move(FocusNavigationDirection.Right); break;
            case Key.Escape or Key.BrowserBack: GoBack(); break;
            case Key.Back when text == null && !IsSearching: GoBack(); break;
            case Key.W when text == null && !IsSearching: MarkWatched(); break;
            case Key.E when text == null && !IsSearching: WatchLater(); break;
            case Key.F11: SetFullscreen(!state.Fullscreen); break;
            default: return;
        }
        e.Handled = true;
    }

    void OnPad(Pad pressed) => OnPad(pressed, false);

    void OnPad(Pad pressed, bool test)
    {
        if (player != null)
        {
            ControlPlayer(pressed);
            return;
        }
        if (!IsActive && !test) return;
        if (pressed.HasFlag(Pad.Up)) Move(FocusNavigationDirection.Up);
        if (pressed.HasFlag(Pad.Down)) Move(FocusNavigationDirection.Down);
        if (pressed.HasFlag(Pad.Left)) Move(FocusNavigationDirection.Left);
        if (pressed.HasFlag(Pad.Right)) Move(FocusNavigationDirection.Right);
        if (pressed.HasFlag(Pad.LB)) StepSection(-1);
        if (pressed.HasFlag(Pad.RB)) StepSection(1);
        if (pressed.HasFlag(Pad.A) && Keyboard.FocusedElement is Button button)
        {
            // Something to watch can also be put aside with a long press, so a short one counts when it ends.
            if (button.DataContext is Card)
            {
                held = button;
                hold.Start();
            }
            else Click(button);
        }
        if (pressed.HasFlag(Pad.B))
        {
            // Only where there is nowhere further back, so a hurried way back cannot close the app.
            if (pages.Count < 2) exit.Start();
            GoBack();
        }
        if (pressed.HasFlag(Pad.X))
        {
            if (IsSearching) EraseSearch();
            else MarkWatched();
        }
        if (pressed.HasFlag(Pad.Y) && side.IsVisible && !IsSearching) Click((Button)nav.Children[0]);
    }

    readonly DispatcherTimer hold = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly DispatcherTimer exit = new() { Interval = TimeSpan.FromSeconds(1) };
    Button? held;

    void OnPadReleased(Pad released)
    {
        ReleasePlayer(released);
        if (released.HasFlag(Pad.B)) exit.Stop();
        if (!released.HasFlag(Pad.A) || !hold.IsEnabled) return;
        hold.Stop();
        if (player == null && held == Keyboard.FocusedElement) Click(held!);
    }

    void AddHeld()
    {
        hold.Stop();
        if (player == null && held == Keyboard.FocusedElement) WatchLater();
    }

    /// <summary>Puts the focused film into the bookmarks for later, or takes it out.</summary>
    void WatchLater()
    {
        if (Keyboard.FocusedElement is not Button { DataContext: Card card }) return;
        Run(async () => Toast(await api.ToggleLater(card.Id) ? $"Добавлено в «{Api.WatchLater}»: {card.Title}" : $"Убрано из «{Api.WatchLater}»: {card.Title}"));
    }

    void StepSection(int step)
    {
        if (!side.IsVisible || section == null) return;
        var i = nav.Children.IndexOf(section) + step;
        if (i >= 0 && i < nav.Children.Count) Click((Button)nav.Children[i]);
    }

    void MarkWatched()
    {
        if (Keyboard.FocusedElement is Button { Uid: not "" } button && pages.TryPeek(out var page)) page.Mark?.Invoke(button.Uid);
    }

    void ShowHint()
    {
        var canMark = pages.TryPeek(out var page) && page.Mark != null;
        hint.Text = gamepad.Connected
            ? "A  выбрать, удерживать: буду смотреть     B  назад" + (pages.Count < 2 ? ", удерживать: закрыть     " : "     ") + (canMark ? "X  просмотрено     " : "") + "Y  поиск     LB / RB  разделы"
            : "Стрелки  перемещение     Enter  выбрать     E  буду смотреть     Esc  назад     " + (canMark ? "W  просмотрено     " : "") + "F11  на весь экран";
    }

    void SetFullscreen(bool on)
    {
        WindowState = WindowState.Normal; // Windows keeps the taskbar visible without this
        WindowStyle = on ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        WindowState = WindowState.Maximized;
        if (state.Fullscreen == on) return;
        state.Fullscreen = on;
        state.Save();
    }

    // ---- helpers ----

    public void Toast(string message)
    {
        toastText.Text = message;
        toast.Visibility = Visibility.Visible;
        toastTimer.Stop();
        toastTimer.Start();
    }

    /// <summary>Runs work started by a click. Errors become a message, never a crash.</summary>
    async void Run(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // the page was closed
        }
        catch (AuthRequiredException)
        {
            if (side.IsVisible || pages.Count == 0) ShowActivation();
        }
        catch (Exception e)
        {
            App.Log(e);
            Toast(Describe(e));
        }
    }

    static string Describe(Exception e) => e is ApiException ? e.Message : $"Ошибка: {e.Message}";

    Brush Brush(string key) => (Brush)FindResource(key);

    static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Find<T>(child)) yield return deeper;
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
