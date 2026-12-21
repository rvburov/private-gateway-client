using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PrivateGateway.Client.Application.Connection;
using PrivateGateway.Client.Application.Import;
using PrivateGateway.Client.Application.Servers;
using PrivateGateway.Client.Application.Settings;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Infrastructure.Demo;
using PrivateGateway.Client.Infrastructure.Storage;
using PrivateGateway.Client.UI.Controls;
using PrivateGateway.Client.UI.Localization;
using PrivateGateway.Client.UI.Services;
using PrivateGateway.Client.UI.ViewModels;
using PrivateGateway.Client.UI.Views;

namespace PrivateGateway.Client.Tests.UI;

/// <summary>Экран «Серверы» на демо-каталоге; снимки — для сверки с docs/design/screens/02-servers.png.</summary>
public sealed class ServersPageTests : WindowHarness
{
    [AvaloniaFact]
    public void Compact_latency_preserves_manual_history_and_has_no_placeholder()
    {
        var server = new ServerProfile("compact", "Проверка", "", ProxyProtocol.Trojan, TransportSecurity.Tls, "192.0.2.10", 443, "tcp", null);
        ServerLatencyText.Of(server).ShouldBe(string.Empty);
        var stale = server with { LatencyMs = 42, IsLatencyStale = true };
        ServerLatencyText.Of(stale).ShouldBe("42 мс");
        ServerLatencyText.Of(stale, card: true).ShouldBe(Loc.Instance["latency.short.stale"]);
        ServerLatencyText.Of(server with { IsMeasuringLatency = true }).ShouldBe("…");
    }

    [AvaloniaTheory]
    [InlineData("Timeout", "Нет связи", "latency.timeout")]
    [InlineData("Tls", "Нет связи", "latency.tls")]
    [InlineData("NameResolution", "Нет связи", "latency.dns")]
    public void Saved_failed_probe_shows_its_reason_and_time_then_updates_when_measured(
        string diagnostic, string label, string detailKey)
    {
        var (_, shell) = Open();
        var store = Service<SqliteServerCatalog>();
        store.Add([LinkParser.Parse("trojan://fake@192.0.2.10:443#Проверка").Server!], null);
        var id = store.Servers.Single().Id;
        store.SetLatency(new Dictionary<string, LatencyResult> { [id] = new(null, LatencyFailure.NoResponse, diagnostic) });
        shell.NavigateCommand.Execute(Pages.Servers);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>();
        var row = page.Groups.SelectMany(g => g.Rows).Single(r => r.Id == id);
        row.LatencyText.ShouldBe(label);
        row.LatencyHint.ShouldContain(Loc.Instance[detailKey]);
        var checkedAt = store.Servers.Single().LatencyCheckedAt.ShouldNotBeNull();
        row.LatencyHint.ShouldContain(Loc.Instance.Format("latency.checkedAt", checkedAt.ToLocalTime().ToString("g", Loc.Instance.Culture)));

        store.SetLatency(new Dictionary<string, LatencyResult> { [id] = new(84, null) });
        Dispatcher.UIThread.RunJobs();
        row = page.Groups.SelectMany(g => g.Rows).Single(r => r.Id == id);
        row.LatencyText.ShouldBe("84 мс");
        row.IsDown.ShouldBeFalse();
        row.LatencyHint.ShouldContain(Loc.Instance["latency.method"]);
        row.LatencyHint.ShouldNotContain(Loc.Instance[detailKey]);
    }

    [AvaloniaFact]
    public async Task List_matches_mockup_when_protected()
    {
        var (window, shell, page) = OpenServers();
        await Connect(shell);

        var group = page.Groups.ShouldHaveSingleItem();
        group.Title.ShouldBe("Основной список · 7");
        group.UpdatedText.ShouldBe("обновлено " + LocalTime(Time.GetUtcNow().AddMinutes(-32)));
        group.Rows.Select(r => r.Name).ShouldBe(
            ["Финляндия 01", "Нидерланды 01", "Германия 02", "Швеция 01", "Польша 03", "США 01", "Турция 01"]);
        var nl = group.Rows[1];
        nl.Tag.ShouldBe("активен");
        nl.Address.ShouldBe("203.0.113.24 · VLESS · REALITY");
        nl.LatencyText.ShouldBe("42 мс");
        group.Rows[5].IsSlow.ShouldBeTrue("148 мс — медленно, серым");
        group.Rows[6].LatencyText.ShouldBe("Нет связи");
        group.Rows[6].IsDown.ShouldBeTrue();
        page.AllTabText.ShouldBe("Все · 7");
        page.HasFilterCount.ShouldBeFalse();
        Snapshot(window, "servers");
    }

    [AvaloniaFact]
    public void Server_with_another_exit_shows_where_it_connects_and_what_sites_see()
    {
        // Отчет пользователя 2026-11-06 17:59: сервер «VPS + прокси» — в списке был только адрес VPS (решение 583).
        var (_, _, page) = OpenServers();
        var catalog = Service<IServerCatalog>();
        var nl = catalog.Servers.Single(s => s.Name == "Нидерланды 01");

        catalog.RememberExit(nl.Id, "198.51.100.77");
        Dispatcher.UIThread.RunJobs();

        page.Groups.SelectMany(g => g.Rows).Single(r => r.Id == nl.Id).Address
            .ShouldBe("203.0.113.24 → выход 198.51.100.77 · VLESS · REALITY");
        catalog.RememberExit(nl.Id, "203.0.113.24");
        Dispatcher.UIThread.RunJobs();
        page.Groups.SelectMany(g => g.Rows).Single(r => r.Id == nl.Id).Address
            .ShouldBe("203.0.113.24 · VLESS · REALITY", "выход совпал с адресом — второй раз не пишется");
    }

    [AvaloniaFact]
    public void Selected_server_is_marked_selected_until_protection_is_on()
    {
        var (_, _, page) = OpenServers();

        var selected = page.Groups.SelectMany(g => g.Rows).Single(r => r.IsSelected);

        selected.Name.ShouldBe("Нидерланды 01");
        selected.Tag.ShouldBe("выбран", "без защиты сервер выбран, но не используется");
    }

    [AvaloniaFact]
    public void Search_narrows_the_list_and_explains_an_empty_result()
    {
        var (window, _, page) = OpenServers();

        Find<TextBox>(window, "Search").Text = "герм";
        Dispatcher.UIThread.RunJobs();
        page.Groups.SelectMany(g => g.Rows).ShouldHaveSingleItem().Name.ShouldBe("Германия 02");

        page.SearchText = "Атлантида";
        Dispatcher.UIThread.RunJobs();
        page.IsEmpty.ShouldBeTrue();
        Text(window, "EmptyText").ShouldBe("Нет серверов по выбранным фильтрам");
    }

    [AvaloniaFact]
    public void Filter_hides_protocols_changes_sort_and_resets()
    {
        var (window, _, page) = OpenServers();

        Press(window, "FilterButton");
        Find<Border>(window, "FilterPanel").IsVisible.ShouldBeTrue();
        page.Protocols.Select(p => p.Name).ShouldBe(["VLESS", "Hysteria2", "TUIC", "WireGuard", "Trojan"]);

        page.Protocols[0].IsOn = false;
        Find<RadioButton>(window, "SortName").IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Text(window, "FilterCount").ShouldBe("2");
        page.Groups.SelectMany(g => g.Rows).Select(r => r.Name)
            .ShouldBe(["Польша 03", "США 01", "Финляндия 01", "Швеция 01"], "без VLESS, по алфавиту");
        Snapshot(window, "servers-filter");

        page.ResetFilterCommand.Execute(null);
        page.CloseFilterCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        page.HasFilterCount.ShouldBeFalse();
        page.Protocols.ShouldAllBe(p => p.IsOn);
        page.Sort.ShouldBe(ServerSort.Latency);
        page.Groups.SelectMany(g => g.Rows).Count().ShouldBe(7);
        Find<Border>(window, "FilterPanel").IsVisible.ShouldBeFalse();
    }

    [AvaloniaFact]
    public void Filter_buttons_scroll_clear_of_the_island_in_a_short_window()
    {
        var (window, _, _) = OpenServers();
        window.Height = 440;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Press(window, "FilterButton");
        window.UpdateLayout();

        var panel = Find<Border>(window, "FilterPanel");
        var island = window.GetVisualDescendants().OfType<IslandNav>().Single();
        var scroll = panel.Child.ShouldBeOfType<ScrollViewer>();
        scroll.Extent.Height.ShouldBeGreaterThan(scroll.Viewport.Height);
        scroll.ScrollToEnd();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var done = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary"));
        done.TranslatePoint(default, scroll)!.Value.Y.ShouldBeGreaterThanOrEqualTo(0d);
        done.TranslatePoint(new Point(0, done.Bounds.Height), scroll)!.Value.Y.ShouldBeLessThanOrEqualTo(scroll.Bounds.Height);
        panel.TranslatePoint(new Point(0, panel.Bounds.Height), island)!.Value.Y.ShouldBeLessThanOrEqualTo(0d);
    }

    [AvaloniaFact]
    public void Filter_closes_on_a_press_outside_it_and_when_leaving_the_page()
    {
        var (window, shell, page) = OpenServers();
        Press(window, "FilterButton");
        var panel = Find<Border>(window, "FilterPanel");

        PressAt(window, panel.TranslatePoint(new Point(panel.Bounds.Width / 2, 6), window)!.Value);
        page.IsFilterOpen.ShouldBeTrue("нажатие в самой панели ее не закрывает");

        // Под панелью — строка другого сервера: нажатие закрывает фильтр и дальше не идет — сервер не переключается.
        var chosen = Service<IServerCatalog>().Selected?.Id;
        var bottom = panel.TranslatePoint(new Point(0, panel.Bounds.Height), window)!.Value.Y;
        var row = Buttons(window)
            .Where(b => b.DataContext is ServerRowViewModel r && r.Id != chosen && b.Classes.Contains("plain"))
            .First(b => b.TranslatePoint(default, window)!.Value.Y > bottom);
        var below = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        PressAt(window, below);
        page.IsFilterOpen.ShouldBeFalse("нажатие мимо панели закрывает ее");
        panel.IsVisible.ShouldBeFalse();
        Service<IServerCatalog>().Selected?.Id.ShouldBe(chosen, "нажатие, закрывшее фильтр, не выбирает сервер под ним");
        shell.Overlay.HasSheet.ShouldBeFalse();

        Press(window, "FilterButton");
        page.IsFilterOpen.ShouldBeTrue();
        shell.NavigateCommand.Execute(Pages.Home);
        Dispatcher.UIThread.RunJobs();
        shell.NavigateCommand.Execute(Pages.Servers);
        Dispatcher.UIThread.RunJobs();
        page.IsFilterOpen.ShouldBeFalse("ушли со страницы — фильтр закрыт");
    }

    [AvaloniaFact]
    public void Filter_without_servers_shows_no_empty_protocols_heading()
    {
        // Без демо-режима и своих серверов список пуст — как у пользователя до первого сервера.
        var (window, shell) = Open(
            gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed),
            demo: false);
        shell.NavigateCommand.Execute(Pages.Servers);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>();

        Press(window, "FilterButton");

        page.Protocols.ShouldBeEmpty();
        Find<Border>(window, "FilterPanel").GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
            .Select(t => t.Text).ShouldNotContain("ПРОТОКОЛЫ");
    }

    private static void PressAt(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Tabs_show_favorites_and_recent_servers()
    {
        var (window, _, page) = OpenServers();

        Find<RadioButton>(window, "TabFavorites").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        var favorites = page.Groups.ShouldHaveSingleItem();
        favorites.Title.ShouldBe("Избранные · 3");
        favorites.HasUpdated.ShouldBeFalse("избранные бывают из разных подписок");
        favorites.Rows.Select(r => r.Name).ShouldBe(["Финляндия 01", "Нидерланды 01", "Германия 02"]);

        Find<RadioButton>(window, "TabRecent").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        page.Groups.ShouldHaveSingleItem().Rows.Select(r => r.Name).ShouldBe(["Нидерланды 01", "Германия 02", "Швеция 01"]);
    }

    [AvaloniaFact]
    public void Empty_favorites_are_explained_whatever_the_sort()
    {
        var (window, _, page) = OpenServers();
        var catalog = Service<IServerCatalog>();
        foreach (var server in catalog.Servers.Where(s => s.IsFavorite).ToList())
        {
            catalog.SetFavorite(server.Id, false);
        }

        page.IsSortByName = true;
        Find<RadioButton>(window, "TabFavorites").IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        page.IsEmpty.ShouldBeTrue();
        Text(window, "EmptyText").ShouldBe("Избранных пока нет. Отметьте сервер звездой в его карточке.",
            "порядок строк ничего не скрывает — это не «ничего не найдено»");
    }

    [AvaloniaFact]
    public async Task Pressing_a_row_while_protected_reconnects_to_that_server()
    {
        var (_, shell, page) = OpenServers();
        await Connect(shell);
        var de = page.Groups[0].Rows.Single(r => r.Name == "Германия 02");

        var choose = de.ChooseCommand.ExecuteAsync(de.Id);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connecting);
        page.Groups[0].Rows.Single(r => r.IsSelected).Name.ShouldBe("Германия 02");

        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        await choose;
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        shell.Protection.Status.ServerId.ShouldBe("demo-de-02");
        shell.Protection.Status.Exit.Ip.ShouldBe("198.51.100.140", "выход — выбранный сервер, а не прежний");
    }

    [AvaloniaFact]
    public void Pressing_a_row_while_off_only_selects_it()
    {
        var (_, shell, page) = OpenServers();
        var se = page.Groups[0].Rows.Single(r => r.Name == "Швеция 01");

        se.ChooseCommand.Execute(se.Id);
        Dispatcher.UIThread.RunJobs();

        shell.Protection.Status.State.ShouldBe(ConnectionState.Off);
        page.Groups[0].Rows.Single(r => r.IsSelected).Name.ShouldBe("Швеция 01");
    }

    [AvaloniaFact]
    public async Task Refresh_spins_the_icon_and_reports_when_done()
    {
        var (window, shell, page) = OpenServers();
        var icon = Find<Button>(window, "RefreshButton").GetVisualDescendants().OfType<Icon>().Single();

        var button = Find<Button>(window, "RefreshButton");
        var refresh = page.RefreshCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        page.IsRefreshing.ShouldBeTrue();
        icon.Classes.ShouldContain("spin");
        (button.IsEffectivelyEnabled, button.Opacity).ShouldBe((true, 1d), "крутится только стрелка — кнопка прежняя (просьба пользователя 2026-11-01)");
        await page.RefreshCommand.ExecuteAsync(null);
        page.IsRefreshing.ShouldBeTrue("повторное нажатие ничего не меняет");

        Time.Advance(DemoServerCatalog.RefreshDelay);
        await refresh;
        WaitFor(() => !page.IsRefreshing);

        icon.Classes.ShouldNotContain("spin");
        shell.Toast.Text.ShouldBe("Проверка серверов завершена");
        WaitFor(() => page.Groups[0].UpdatedText == "обновлено " + LocalTime(Time.GetUtcNow()));
    }

    [AvaloniaFact]
    public void Plus_opens_import()
    {
        var (_, shell, page) = OpenServers();

        page.AddCommand.Execute(null);

        shell.CurrentKey.ShouldBe(Pages.Add);
    }

    [AvaloniaFact]
    public void English_labels_switch_at_once()
    {
        var (window, _, page) = OpenServers();

        Loc.Instance.SetLanguage("en");
        Dispatcher.UIThread.RunJobs();

        page.AllTabText.ShouldBe("All · 7");
        page.Groups[0].Rows[^1].LatencyText.ShouldBe("No connection");
        page.Groups[0].Rows[1].Tag.ShouldBe("selected");
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        texts.ShouldContain("Servers");
        texts.ShouldContain("ОСНОВНОЙ СПИСОК · 7", "название подписки дал пользователь — не переводится");
        Snapshot(window, "servers-en");
    }

    private (MainWindow Window, ShellViewModel Shell, ServersPageViewModel Page) OpenServers()
    {
        var (window, shell) = Open();
        shell.NavigateCommand.Execute(Pages.Servers);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>());
    }

    private static string LocalTime(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
}
