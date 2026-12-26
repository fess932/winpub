using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WinPub;

public partial class MainWindow
{
    TextBox? searchBox;

    bool IsSearching => searchBox is { IsVisible: true };

    // ---- activation ----

    void ShowActivation()
    {
        side.Visibility = Visibility.Collapsed;
        while (pages.Count > 0) pages.Pop().Closed.Cancel();
        var code = new TextBlock { FontSize = 96, FontWeight = FontWeights.Bold, Foreground = Brush("Accent"), Text = "·····", HorizontalAlignment = HorizontalAlignment.Center };
        var where = new TextBlock { FontSize = 24, TextAlignment = TextAlignment.Center, Text = "Получаю код…" };
        var status = new TextBlock { Foreground = Brush("Muted"), TextAlignment = TextAlignment.Center, Margin = new(0, 24, 0, 0) };
        var header = Header("Привяжи устройство");
        header.TextAlignment = TextAlignment.Center;
        var page = new Page(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 900,
            Children = { header, where, code, status },
        });
        Push(page);
        Run(async () =>
        {
            var ct = page.Closed.Token;
            while (true)
            {
                try
                {
                    var device = await api.GetDeviceCode(ct);
                    code.Text = device.UserCode;
                    where.Text = $"Открой {device.Url.Replace("https://", "")} на телефоне или компьютере и введи код:";
                    status.Text = "Жду подтверждения. Приложение продолжит само.";
                    for (var left = device.ExpiresIn; left > 0; left -= device.Interval)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(device.Interval), ct);
                        if (!await api.TryActivate(device, ct)) continue;
                        ShowHome();
                        Run(async () =>
                        {
                            if (!await api.SetUpDevice()) Toast("Не удалось включить 4K и HDR. Включи их для WinPub на сайте: Мои устройства → настройки.");
                        });
                        return;
                    }
                }
                catch (AuthRequiredException)
                {
                    // the code has expired: get a new one
                }
                catch (Exception e) when (e is ApiException or System.Net.Http.HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    status.Text = "Нет связи с kino.pub, пробую ещё раз…";
                    await Task.Delay(5000, ct);
                }
            }
        });
    }

    // ---- lists ----

    Page CatalogPage(string type) => TabsPage(
        ("Новые", $"items/fresh?type={type}"), ("Популярные", $"items/popular?type={type}"),
        ("Горячие", $"items/hot?type={type}"), ("Все", $"items?type={type}"));

    Page BookmarksPage()
    {
        var body = new DockPanel();
        var page = new Page(body);
        (string, string)[] Folders(System.Text.Json.Nodes.JsonNode answer) =>
            [.. Api.Array(answer["items"]).Select(f => (Api.Str(f["title"]) ?? "", $"bookmarks/{Api.Int(f["id"])}"))];
        void Show((string, string)[] folders)
        {
            body.Children.Clear();
            if (folders.Length == 0) body.Children.Add(Message("Папок с закладками пока нет. Их можно создать на сайте."));
            else FillTabs(page, body, folders);
        }
        Run(async () =>
        {
            var stored = await api.GetStored("bookmarks") is { } s ? Folders(s.Data) : null;
            if (stored != null) Show(stored);
            var fresh = Folders(await api.Get("bookmarks", page.Closed.Token, store: true));
            if (stored == null || !fresh.SequenceEqual(stored)) Show(fresh);
        });
        return page;
    }

    Page TabsPage(params (string Title, string Path)[] tabs)
    {
        var body = new DockPanel();
        var page = new Page(body);
        FillTabs(page, body, tabs);
        return page;
    }

    void FillTabs(Page page, DockPanel body, (string Title, string Path)[] tabs)
    {
        var bar = new WrapPanel { Margin = new(32, 24, 32, 8) };
        DockPanel.SetDock(bar, Dock.Top);
        var content = new ContentControl { Focusable = false };
        body.Children.Add(bar);
        body.Children.Add(content);
        CancellationTokenSource? shown = null;
        foreach (var (title, path) in tabs)
        {
            var tab = new Button { Content = title };
            tab.Click += (_, _) =>
            {
                Choose(bar, tab);
                shown?.Cancel();
                shown = CancellationTokenSource.CreateLinkedTokenSource(page.Closed.Token);
                var ct = shown.Token;
                content.Content = CardGrid(page, (n, stored) => api.GetCards(path, n, stored, ct), ct);
            };
            bar.Children.Add(tab);
        }
        Click((Button)bar.Children[0]);
    }

    Page WatchingPage()
    {
        var body = new DockPanel();
        var page = new Page(body);
        body.Children.Add(CardGrid(page, (_, stored) => api.GetWatching(stored, page.Closed.Token), page.Closed.Token,
            "Здесь появятся начатые фильмы и сериалы.", reload: true));
        return page;
    }

    /// <summary>
    /// Posters that load page after page while the user scrolls. The stored first page shows at once and is
    /// then checked against the site; deeper pages come from disk as long as the first one has not changed.
    /// </summary>
    // shortcut: cards are not virtualized, fine for hundreds; add a virtualizing panel if thousands get slow
    ScrollViewer CardGrid(Page page, Func<int, bool, Task<CardPage?>> load, CancellationToken ct, string empty = "Здесь пусто.", bool reload = false)
    {
        var grid = new WrapPanel { Margin = new(32, 24, 14, 24) };
        var scroll = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var (next, busy, unchanged) = (1, false, false);

        void Show(CardPage cards, bool replace)
        {
            var had = grid.Children.OfType<Button>().ToDictionary(b => b.Uid);
            var focus = replace && Keyboard.FocusedElement is Button b && grid.IsAncestorOf(b) ? b.Uid : null;
            if (replace) grid.Children.Clear();
            foreach (var card in cards.Cards.DistinctBy(c => c.Id))
            {
                var old = had.GetValueOrDefault($"card{card.Id}");
                if (old != null && !replace) continue; // the list moved between two pages
                grid.Children.Add(old?.DataContext is Card same && same == card ? old : CardButton(card, ct));
            }
            next = cards.More && cards.Cards.Count > 0 ? next + 1 : 0;
            if (grid.Children.Count == 0) grid.Children.Add(Message(empty));
            if (focus != null) FocusAgain(page, focus);
            else FocusArrived(page);
        }

        void LoadMore() => Run(async () =>
        {
            if (busy || next == 0) return;
            busy = true;
            var stored = await load(next, true);
            ct.ThrowIfCancellationRequested();
            if (stored != null && next > 1 && unchanged)
            {
                Show(stored, false);
                busy = false;
                return;
            }
            var preview = next == 1 ? stored : null;
            var status = new TextBlock { Text = "Загружаю…", Foreground = Brush("Muted"), Margin = new(4) };
            if (preview != null) Show(preview, true);
            else grid.Children.Add(status);
            try
            {
                var fresh = (await load(preview != null ? 1 : next, false))!;
                ct.ThrowIfCancellationRequested();
                grid.Children.Remove(status);
                if (preview == null) Show(fresh, false);
                else if (fresh.Cards.SequenceEqual(preview.Cards)) unchanged = true;
                else
                {
                    next = 1;
                    Show(fresh, true);
                }
            }
            catch (Exception e) when (e is not AuthRequiredException && !ct.IsCancellationRequested)
            {
                App.Log(e);
                grid.Children.Remove(status);
                Toast(Describe(e));
                if (preview == null)
                {
                    var retry = new Button { Content = "Повторить", Uid = "retry", VerticalAlignment = VerticalAlignment.Top };
                    retry.Click += (_, _) => { grid.Children.Remove(retry); busy = false; LoadMore(); };
                    grid.Children.Add(retry);
                    return; // still busy: only the button tries again
                }
                unchanged = true; // no connection: what is stored is all there is
            }
            busy = false;
        });
        if (reload) page.Returned = () =>
        {
            if (busy) return;
            next = 1;
            LoadMore();
        };
        scroll.ScrollChanged += (_, _) =>
        {
            if (scroll.VerticalOffset + scroll.ViewportHeight * 2 > scroll.ExtentHeight) LoadMore();
        };
        return scroll;
    }

    /// <summary>After a page was rebuilt, focuses the control that had the focus before.</summary>
    void FocusAgain(Page page, string uid) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (!IsOpen(page)) return;
        if (Find<Button>(page.View).FirstOrDefault(b => b.Uid == uid) is { } same)
        {
            same.Focus();
            same.BringIntoView();
        }
        else FocusPage();
    });

    Button CardButton(Card card, CancellationToken ct)
    {
        var button = new Button
        {
            Style = (Style)FindResource("Card"), DataContext = card, Uid = $"card{card.Id}", Background = Brushes.Transparent,
            Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = card.Title, FontSize = 16, MaxHeight = 44, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = card.Subtitle, FontSize = 15, Foreground = Brush("Muted"), Margin = new(0, 2, 0, 0) },
                },
            },
        };
        System.Windows.Automation.AutomationProperties.SetName(button, card.Title);
        button.Click += (_, _) => Push(ItemPage(card.Id));
        LoadPoster(card.Poster, 196, button, ct);
        return button;
    }

    async void LoadPoster(string? url, int width, Control target, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(url)) return;
        try
        {
            var pixels = (int)(width * VisualTreeHelper.GetDpi(this).DpiScaleX * Zoom);
            target.Background = await Task.Run(async () =>
            {
                // Fetched first: an image belongs to the thread that creates it, and await may change threads.
                var bytes = await api.GetImage(url, ct);
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = new MemoryStream(bytes);
                image.DecodePixelWidth = pixels;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                return brush;
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // the page was closed
        }
        catch (Exception e)
        {
            App.Log($"{url}: {e.Message}"); // a card without a poster still works
        }
    }

    // ---- search ----

    Page SearchPage()
    {
        var box = searchBox = new TextBox { FontSize = 24 };
        System.Windows.Automation.AutomationProperties.SetName(box, "Название, актёр или режиссёр");
        var results = new ContentControl { Focusable = false };
        var body = new DockPanel();
        var page = new Page(body);
        CancellationTokenSource? running = null;

        void Search()
        {
            running?.Cancel();
            running = CancellationTokenSource.CreateLinkedTokenSource(page.Closed.Token);
            var ct = running.Token;
            var query = box.Text.Trim();
            if (query.Length < 2)
            {
                results.Content = SearchHistory(box);
                return;
            }
            Run(async () =>
            {
                await Task.Delay(400, ct); // the user is still typing
                results.Content = CardGrid(page, (n, stored) => api.GetCards($"items/search?q={Api.Q(query)}", n, stored, ct), ct, "Ничего не нашлось.");
            });
        }
        box.TextChanged += (_, _) => Search();
        // A query is worth remembering once it led somewhere.
        results.AddHandler(Button.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if ((e.OriginalSource as Button)?.DataContext is Card && box.Text.Trim() is { Length: > 1 } query) state.AddSearch(query);
        }), true);

        var keys = ScreenKeyboard(box);
        var left = new StackPanel { Width = 432, Margin = new(32, 24, 0, 24), Children = { box, keys } };
        DockPanel.SetDock(left, Dock.Left);
        body.Children.Add(left);
        body.Children.Add(results);
        // Typing on a real keyboard works wherever the focus is.
        body.PreviewTextInput += (_, e) =>
        {
            if (e.OriginalSource is TextBox || string.IsNullOrWhiteSpace(e.Text) || char.IsControl(e.Text[0])) return;
            box.Focus();
            box.AppendText(e.Text);
            box.CaretIndex = box.Text.Length;
            e.Handled = true;
        };
        Search();
        return page;
    }

    FrameworkElement SearchHistory(TextBox box)
    {
        var list = new StackPanel { Margin = new(32, 24, 32, 24) };
        list.Children.Add(Message(state.Searches.Count > 0 ? "Недавние запросы" : "Введи название, актёра или режиссёра."));
        foreach (var query in state.Searches)
        {
            var button = new Button { Content = query, HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => { box.Text = query; box.CaretIndex = query.Length; };
            list.Children.Add(button);
        }
        return new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    /// <summary>On-screen keyboard for the gamepad.</summary>
    StackPanel ScreenKeyboard(TextBox box)
    {
        const string russian = "абвгдеёжзийклмнопрстуфхцчшщъыьэюя", english = "abcdefghijklmnopqrstuvwxyz";
        var letters = new WrapPanel();
        var isRussian = true;
        void Type(string text)
        {
            box.AppendText(text);
            box.CaretIndex = box.Text.Length;
        }
        Button Key(string title, double width, Action press)
        {
            var key = new Button { Content = title, Width = width, Height = 50, Padding = new(0), Margin = new(0, 0, 6, 6), FontSize = 20 };
            key.Click += (_, _) => press();
            return key;
        }
        void Fill()
        {
            letters.Children.Clear();
            foreach (var c in (isRussian ? russian : english) + "0123456789") letters.Children.Add(Key(c.ToString(), 48, () => Type(c.ToString())));
        }
        Fill();
        Button language = null!;
        language = Key("ABC", 102, () =>
        {
            isRussian = !isRussian;
            language.Content = isRussian ? "ABC" : "АБВ";
            Fill();
        });
        var bottom = new WrapPanel
        {
            Children = { language, Key("Пробел", 156, () => Type(" ")), Key("Стереть", 156, EraseSearch) },
        };
        return new() { Margin = new(0, 16, 0, 0), Children = { letters, bottom } };
    }

    void EraseSearch()
    {
        if (searchBox is not { Text.Length: > 0 } box) return;
        box.Text = box.Text[..^1];
        box.CaretIndex = box.Text.Length;
    }

    // ---- film or serial ----

    /// <summary>Shows what is known at once, then brings it up to date.</summary>
    Page ItemPage(int id, Item? known = null)
    {
        var body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = Message("Загружаю…") };
        var page = new Page(body);
        Run(async () =>
        {
            var shown = known ?? await api.GetStoredItem(id);
            var update = Update(shown);
            page.Mark = uid => Run(() => Mark(uid, update));
            if (shown != null)
            {
                FillItem(page, body, shown, update);
                FocusPage();
            }
            try
            {
                var fresh = await update;
                if (shown != null && fresh.Same(shown)) return;
                var focused = shown != null && Keyboard.FocusedElement is Button b && body.IsAncestorOf(b) ? b.Uid : null;
                FillItem(page, body, fresh, update, ChosenSeason(body));
                if (focused != null) FocusAgain(page, focused);
                else FocusPage();
            }
            catch (Exception e) when (e is not AuthRequiredException && !page.Closed.IsCancellationRequested)
            {
                App.Log(e);
                var retry = new Button { Content = "Повторить", HorizontalAlignment = HorizontalAlignment.Left };
                retry.Click += (_, _) => { if (IsOpen(page)) Replace(ItemPage(id)); };
                body.Content = new StackPanel { Margin = new(32), Children = { Message(Describe(e)), retry } };
                FocusPage();
            }
        });
        return page;

        async Task Mark(string uid, Task<Item> update)
        {
            var item = await update;
            var index = uid == "play" && item.Next is { } next ? item.Videos.IndexOf(next)
                : item.Videos.FindIndex(v => uid == $"episode{v.Season}-{v.Number}");
            if (index < 0) return;
            var video = item.Videos[index];
            var watched = video.Status != 1;
            item.Videos[index] = video = video with { Status = watched ? 1 : 0, Time = watched ? video.Duration : 0 };
            // Goes the same way as a position, so it also survives a lost connection.
            state.Positions[State.Key(id, video.Season, video.Number)] =
                new(id, video.Season, video.Number, video.Time, video.Duration, watched, Saved: DateTime.UtcNow);
            state.Save();
            SendPositions();
            FillItem(page, body, item, update, ChosenSeason(body));
            FocusAgain(page, uid);
        }

        // Without a connection the stored item stays.
        async Task<Item> Update(Item? shown)
        {
            try
            {
                return await api.GetItem(id, page.Closed.Token);
            }
            catch (ApiException e) when (shown != null)
            {
                App.Log(e.Message);
                return shown;
            }
        }
    }

    static string? ChosenSeason(ScrollViewer body) => Find<Button>(body).FirstOrDefault(b => b.Uid.StartsWith("season") && b.Tag != null)?.Uid;

    void FillItem(Page page, ScrollViewer body, Item item, Task<Item> update, string? season = null)
    {
        var poster = new ContentControl
        {
            Width = 300, Height = 440, Margin = new(0, 0, 36, 0), VerticalAlignment = VerticalAlignment.Top, Focusable = false,
            Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
                """
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ContentControl">
                  <Border CornerRadius="14" Background="{TemplateBinding Background}"/>
                </ControlTemplate>
                """),
        };
        LoadPoster(item.Poster, 300, poster, page.Closed.Token);

        var details = new StackPanel { MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        details.Children.Add(Header(item.Title));
        details.Children.Add(new TextBlock { Text = item.Info, Foreground = Brush("Muted"), Margin = new(0, 0, 0, 20) });
        if (item.Next is { } next)
        {
            var actions = new WrapPanel();
            var resume = next.Resume > 0;
            var label = item.Videos.Count > 1 ? $"{(resume ? "Продолжить" : "Смотреть")} {EpisodeName(next)}" : resume ? "Продолжить" : "Смотреть";
            var play = new Button { Content = resume ? $"{label} с {Clock(next.Resume)}" : label, Uid = "play", Tag = "on", DataContext = new Card(item.Id, item.Title, "", null), FontSize = 22, Padding = new(28, 12, 28, 12) };
            play.Click += (_, _) => Run(() => Watch(update, next));
            actions.Children.Add(play);
            if (resume)
            {
                var restart = new Button { Content = "С начала", Uid = "restart", FontSize = 22, Padding = new(28, 12, 28, 12) };
                restart.Click += (_, _) => Run(() => Watch(update, next, restart: true));
                actions.Children.Add(restart);
            }
            details.Children.Add(actions);
        }
        else
        {
            details.Children.Add(Message("Видео ещё не загружено."));
        }
        details.Children.Add(new TextBlock { Text = item.Plot, LineHeight = 27, Margin = new(0, 14, 0, 24) });
        if (item.Videos.Count > 1) AddEpisodes(details, item, update, season);

        var layout = new DockPanel { Margin = new(32, 32, 32, 24) };
        DockPanel.SetDock(poster, Dock.Left);
        layout.Children.Add(poster);
        layout.Children.Add(details);
        var offset = body.VerticalOffset;
        body.Content = layout;
        body.UpdateLayout();
        body.ScrollToVerticalOffset(offset);
    }

    void AddEpisodes(StackPanel details, Item item, Task<Item> update, string? chosen)
    {
        var seasons = new WrapPanel();
        var episodes = new StackPanel { Margin = new(0, 8, 0, 0) };
        chosen ??= $"season{item.Next?.Season}";
        foreach (var season in item.Videos.GroupBy(v => v.Season))
        {
            var button = new Button { Content = $"Сезон {season.Key}", Uid = $"season{season.Key}" };
            button.Click += (_, _) =>
            {
                Choose(seasons, button);
                episodes.Children.Clear();
                foreach (var video in season) episodes.Children.Add(EpisodeButton(video, update));
            };
            seasons.Children.Add(button);
            if (button.Uid == chosen) Click(button);
        }
        if (item.IsSerial) details.Children.Add(seasons);
        details.Children.Add(episodes);
    }

    Button EpisodeButton(Video video, Task<Item> update)
    {
        var state = video.Status == 1 ? "✓ просмотрено" : video.Resume > 0 ? $"{Clock(video.Resume)} из {Clock(video.Duration)}" : Clock(video.Duration);
        var title = new TextBlock { Text = $"{video.Number}.  {(video.Title == "" ? "Серия " + video.Number : video.Title)}", TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        var right = new TextBlock { Text = state, Margin = new(24, 0, 0, 0), Opacity = 0.7 };
        DockPanel.SetDock(right, Dock.Right);
        var button = new Button
        {
            Uid = $"episode{video.Season}-{video.Number}",
            Content = new DockPanel { Children = { right, title } }, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new(0, 0, 0, 6),
        };
        System.Windows.Automation.AutomationProperties.SetName(button, $"{title.Text}, {state}");
        button.Click += (_, _) => Run(() => Watch(update, video));
        return button;
    }

    static string EpisodeName(Video v) => v.Season > 0 ? $"S{v.Season:00}E{v.Number:00}" : $"часть {v.Number}";

    static string Clock(int seconds) => TimeSpan.FromSeconds(seconds) is { TotalHours: >= 1 } t ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{TimeSpan.FromSeconds(seconds):m\\:ss}";

    // ---- settings ----

    Page SettingsPage()
    {
        var body = new StackPanel { Margin = new(32, 32, 32, 24), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(Header("Настройки"));
        Choice("Максимальное качество", [("Лучшее", 0), ("1080p", 1920), ("720p", 1280), ("480p", 854)], state.MaxWidth, v => state.MaxWidth = v);
        Choice("Картинка", [("Улучшенная", true), ("Обычная", false)], state.BetterPicture, v => state.BetterPicture = v);
        Choice("Квадраты в тёмных сценах", [("Сглаживать", true), ("Не трогать", false)], state.SmoothSquares, v => state.SmoothSquares = v);
        Choice("Полный экран в фильме", [("Монопольный", true), ("Окном", false)], state.ExclusiveScreen, v => state.ExclusiveScreen = v);
        var card = Picture.GpuName();
        var gpu = Picture.Parse(card);
        (string, Motion)[] motions = [("Как в фильме", Motion.Plain), ("Без рывков", Motion.Smooth)];
        if (Picture.CanGenerate(gpu)) motions = [.. motions, ("Генерация кадров", Motion.Generated)];
        Choice("Плавность", motions, state.Motion, v => state.Motion = v);
        if (Picture.Upscaler(gpu) != null)
            Choice("Апскейл видеокартой до 4K", [("Выключен", false), (gpu == Gpu.Nvidia ? "RTX Super Resolution" : "Intel Super Resolution", true)], state.GpuUpscale, v => state.GpuUpscale = v);
        Choice("Герцовка экрана под фильм", [("Выключена", false), ("Включена", true)], state.MatchRate, v => state.MatchRate = v);
        Choice("Декодирование видео", [("Видеокарта", false), ("Процессор", true)], state.SoftwareDecoding, v => state.SoftwareDecoding = v);
        Choice("Одновременных запросов", [("1", 1), ("2", 2), ("4", 4), ("8", 8)], state.Requests, v => api.Gate.Max = state.Requests = v);
        Choice("Окно", [("Обычное", false), ("На весь экран", true)], state.Fullscreen, SetFullscreen);
        body.Children.Add(Message("HDR идёт на экран напрямую, если в Windows включён режим HDR (Win + Alt + B). Если видео дёргается, поставь обычную картинку. Если на нём битые пиксели, попробуй процессор."));
        body.Children.Add(Message($"Видеокарта: {card}"));
        var logout = new Button { Content = "Выйти из аккаунта", HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 24, 0, 0) };
        var sure = false;
        logout.Click += (_, _) =>
        {
            if (sure)
            {
                api.Logout();
                ShowActivation();
                return;
            }
            sure = true;
            logout.Content = "Точно выйти? Придётся снова вводить код";
        };
        logout.LostKeyboardFocus += (_, _) =>
        {
            sure = false;
            logout.Content = "Выйти из аккаунта";
        };
        body.Children.Add(logout);
        body.Children.Add(new TextBlock { Text = $"Версия {App.Version.ToString(3)}", Foreground = Brush("Muted"), Margin = new(0, 14, 0, 0) });
        return new(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        void Choice<T>(string title, (string Title, T Value)[] options, T current, Action<T> set)
        {
            var row = new WrapPanel { Margin = new(0, 0, 0, 14) };
            foreach (var (name, value) in options)
            {
                var button = new Button { Content = name, Tag = Equals(value, current) ? "on" : null };
                button.Click += (_, _) => { set(value); state.Save(); Choose(row, button); };
                row.Children.Add(button);
            }
            body.Children.Add(new TextBlock { Text = title, Margin = new(0, 0, 0, 8) });
            body.Children.Add(row);
        }
    }

    // ---- update ----

    readonly Updater updater = new();

    async void CheckForUpdate()
    {
        try
        {
            await Task.Run(() => Updater.CleanUp(AppContext.BaseDirectory));
            if (App.Version == new Version(0, 0, 0, 0) || await updater.Check(App.Version) is not { } release) return;
            AddSection("Обновление", () => UpdatePage(release));
            Toast($"Вышла версия {release.Version.ToString(3)}. Она в разделе «Обновление».");
        }
        catch (Exception e)
        {
            App.Log($"update: {e.Message}"); // the next start tries again
        }
    }

    Page UpdatePage(Release release)
    {
        var status = Message($"Сейчас стоит {App.Version.ToString(3)}. Загрузка около 90 МБ, потом WinPub перезапустится сам.");
        var update = new Button { Content = "Обновить", Tag = "on", HorizontalAlignment = HorizontalAlignment.Left, FontSize = 22, Padding = new(28, 12, 28, 12) };
        var page = new Page(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new(32), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left,
                Children = { Header($"Версия {release.Version.ToString(3)}"), status, update, Message(release.Notes) },
            },
        });
        var busy = false;
        update.Click += (_, _) => Run(async () =>
        {
            if (busy) return;
            busy = true;
            try
            {
                await updater.Download(release, AppContext.BaseDirectory, p => status.Text = $"Загружаю: {p}%", page.Closed.Token);
                page.Closed.Token.ThrowIfCancellationRequested();
                if (player != null) throw new ApiException("Сначала закрой фильм.");
                Updater.Install(AppContext.BaseDirectory);
                App.Restart();
            }
            catch (Exception e) when (!page.Closed.IsCancellationRequested)
            {
                App.Log(e);
                status.Text = e is UnauthorizedAccessException ? "Нет прав на запись в папку WinPub. Перенеси её, например, в Документы." : $"Не получилось обновить. {Describe(e)}";
                busy = false;
            }
        });
        return page;
    }

    // ---- small parts ----

    static void Choose(Panel group, Button chosen)
    {
        foreach (Button b in group.Children) b.Tag = b == chosen ? "on" : null;
    }

    static TextBlock Header(string text) => new() { Text = text, FontSize = 36, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 12) };

    TextBlock Message(string text) => new() { Text = text, Foreground = Brush("Muted"), Margin = new(0, 0, 0, 16) };
}
