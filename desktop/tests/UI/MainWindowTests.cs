using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PrivateGateway.Client.Application.Connection;
using PrivateGateway.Client.Application.Import;
using PrivateGateway.Client.Application.Servers;
using PrivateGateway.Client.Application.Settings;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Infrastructure.Demo;
using PrivateGateway.Client.UI.Controls;
using PrivateGateway.Client.UI.Localization;
using PrivateGateway.Client.UI.Services;
using PrivateGateway.Client.UI.ViewModels;
using PrivateGateway.Client.UI.Views;

// Одна коллекция на сборку: словарь языка и окна — общие, тесты идут по одному.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace PrivateGateway.Client.Tests.UI;

/// <summary>
/// Главный экран и островок. Снимки каждого состояния — для сверки с макетом
/// (docs/design/screens/01-main.png).
/// </summary>
public sealed class MainWindowTests : WindowHarness
{
    [AvaloniaFact]
    public void Starts_off_with_real_ip_visible_to_sites()
    {
        var (window, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;

        Text(window, "StatusTitle").ShouldBe("IP открыт");
        main.WebIp.ShouldBe("198.51.100.7");
        main.RealIpState.ShouldBe("виден сайтам");
        main.ServerTitle.ShouldBe("Нидерланды 01");
        main.ServerMeta.ShouldBe("VLESS · REALITY · порт 443");
        Text(window, "StateLabel").ShouldBe("Выключено");
        Snapshot(window, "main-off");
    }

    /// <summary>
    /// Сеть машины называет служба: без службы сеть не известна, а не «Нет сети» — интернет у человека при этом есть.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(ServiceKind.None, "Сеть не известна — служба не запущена")]
    [InlineData(ServiceKind.Installed, "Сеть не определена")]
    public void Network_line_without_a_service_says_the_network_is_unknown(ServiceKind kind, string line)
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, kind));
        var main = (MainPageViewModel)shell.CurrentPage!;

        main.NetworkText.ShouldBe(line);
    }

    [AvaloniaFact]
    public void Shield_connects_through_connecting_to_connected()
    {
        var (window, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;

        Press(window, "Power");
        Text(window, "StatusTitle").ShouldBe("Подключение…");
        Text(window, "StateLabel").ShouldBe("Подключение");
        shell.Protection.IsBusy.ShouldBeTrue();
        shell.Protection.ToggleCommand.CanExecute(null).ShouldBeTrue("подключение можно прервать кнопкой");
        main.WebIp.ShouldBe("—");
        Snapshot(window, "main-connecting");

        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);

        Text(window, "StatusTitle").ShouldBe("IP скрыт");
        Text(window, "StateLabel").ShouldBe("Защищено");
        main.StatusSubtitle.ShouldBe("Трафик зашифрован");
        main.WebIp.ShouldBe("203.0.113.24");
        main.WebIpMeta.ShouldBe("Амстердам · дата-центр · AS64500");
        main.RealIpState.ShouldBe("скрыт");
        main.Chips.Select(c => c.Value).ShouldBe(["через туннель", "применены", "нет обхода", "Kill Switch вкл"]);
        main.PingText.ShouldBe("42");

        Time.Advance(new TimeSpan(2, 14, 9));
        main.TimerText.ShouldBe("02:14:09");
        Snapshot(window, "main-connected");

        Press(window, "Power");
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Off);
        Text(window, "StatusTitle").ShouldBe("IP открыт");
    }

    [AvaloniaFact]
    public void Strict_mode_shield_closes_the_network_and_opens_the_tunnel_without_asking()
    {
        var (window, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;
        Service<SettingsService>().Update(s => s with { KillSwitch = true, Protection = s.Protection with { StrictMode = true } });
        Press(window, "Power");
        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);

        Press(window, "Power");
        WaitFor(() => shell.Protection.Status.StrictBlock);

        (Text(window, "StatusTitle"), main.StatusSubtitle, Text(window, "StateLabel"))
            .ShouldBe(("Интернет заблокирован", "Строгий режим: без VPN сеть закрыта", "Блокировка"));
        shell.Protection.ActionText.ShouldBe(Loc.Instance["power.action.connect"], "щит в строгом режиме включает защиту");
        (main.CheckedText, main.CheckActionText).ShouldBe(("Выключается в «Защите и утечках»", "Вход в Wi-Fi"), "подключает щит, а сеть отеля без входа не пустит");
        Snapshot(window, "main-strict");

        Press(window, "Power");
        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);

        shell.Overlay.HasDialog.ShouldBeFalse("о снятии защиты спрашивать не о чем — она включается");
    }

    [AvaloniaFact]
    public async Task Strict_block_pauses_for_wifi_sign_in_and_closes_the_network_after()
    {
        var (window, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;
        Service<SettingsService>().Update(s => s with { KillSwitch = true, Protection = s.Protection with { StrictMode = true } });
        Press(window, "Power");
        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        Press(window, "Power");
        WaitFor(() => shell.Protection.Status.StrictBlock);

        var open = main.CheckActionCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        var dialog = shell.Overlay.Dialog.ShouldNotBeNull();
        dialog.Text.ShouldBe(Loc.Instance["pause.dialog.textStrict"], "после паузы сеть закроется, а не вернется VPN");
        dialog.SecondaryCommand.Execute(null);
        await open;
        WaitFor(() => shell.Protection.Status.IsPaused);

        Urls.Opened.ShouldBe([CaptivePortal.CheckPage]);
        shell.Toast.Text.ShouldBe("Пауза на 5 минут: войдите в сеть на открывшейся странице");
        Find<Border>(window, "PauseBanner").IsVisible.ShouldBeTrue();
        Find<Button>(window, "ResumeButton").Content.ShouldBe("Закрыть сеть");
        (Text(window, "StatusTitle"), main.CheckedText).ShouldBe(("Защита на паузе", "После паузы сеть снова закроется"));
        (shell.Protection.Tone, shell.Protection.ActionText).ShouldBe((Tone.Partial, "Включить защиту"), "вошли в сеть — щит подключает VPN");
        Snapshot(window, "main-strict-paused");

        Press(window, "ResumeButton");
        WaitFor(() => !shell.Protection.Status.IsPaused);

        (shell.Protection.Status.State, shell.Protection.Status.StrictBlock).ShouldBe((ConnectionState.Blocked, true));
        (Text(window, "StatusTitle"), main.StatusSubtitle, shell.Protection.Tone).ShouldBe(("Интернет заблокирован", "Строгий режим: без VPN сеть закрыта", Tone.Blocked));

        (await Service<ConnectionController>().PauseForCaptivePortalAsync()).ShouldBeTrue();
        WaitFor(() => shell.Protection.Status.IsPaused);
        Time.Advance(ConnectionController.CaptivePause);
        WaitFor(() => !shell.Protection.Status.IsPaused);
        shell.Protection.Status.StrictBlock.ShouldBeTrue("пауза кончилась сама — сеть снова закрыта");

        (await Service<ConnectionController>().PauseForCaptivePortalAsync()).ShouldBeTrue();
        WaitFor(() => shell.Protection.Status.IsPaused);
        Press(window, "Power");
        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);

        (shell.Overlay.HasDialog, shell.Protection.Status.IsPaused, shell.Protection.Status.StrictBlock).ShouldBe((false, false, false));
    }

    [AvaloniaFact]
    public async Task Copy_puts_exit_ip_into_clipboard_and_shows_toast()
    {
        var (window, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;
        await Connect(shell);

        await main.CopyIpCommand.ExecuteAsync(null);

        Clipboard.Text.ShouldBe("203.0.113.24");
        shell.Toast.IsVisible.ShouldBeTrue();
        shell.Toast.Text.ShouldBe("IP скопирован");
        Snapshot(window, "main-toast");
    }

    [AvaloniaFact]
    public async Task Hidden_ip_is_masked_and_cannot_be_copied()
    {
        var (_, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;
        await Connect(shell);

        main.ToggleIpMaskCommand.Execute(null);

        main.WebIp.ShouldBe("***.*.***.**");
        main.CanCopyIp.ShouldBeFalse();
    }

    [AvaloniaFact]
    public void Unmeasured_real_ip_says_so_under_protection_instead_of_vanishing()
    {
        ScriptedService? service = null;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time,
            () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed));
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        // Служба запустилась под блоком при обрыве: до подключения сеть закрыта, реальный IP не измерен (отчет 2026-11-06).
        service!.Push(s => s.MoveTo(ConnectionState.Connecting, Time.GetUtcNow()).MoveTo(ConnectionState.Connected, Time.GetUtcNow())
            with
        { Exit = ExitInfo.Unknown with { Ip = "203.0.113.24", DirectIp = null } });
        Dispatcher.UIThread.RunJobs();

        main.HasRealIp.ShouldBeFalse();
        main.IsRealIpUnknown.ShouldBeTrue("строка не пропадает молча");
        Text(window, "RealIpUnknown").ShouldBe("Ваш реальный IP: не определен · скрыт");
        Find<TextBlock>(window, "RealIpUnknown").IsEffectivelyVisible.ShouldBeTrue();
        ToolTip.GetTip(Find<TextBlock>(window, "RealIpUnknown")).ShouldBe(Loc.Instance["ip.real.unknown.hint"]);

        service.Push(s => s with { Exit = s.Exit with { DirectIp = "198.51.100.7" } });
        Dispatcher.UIThread.RunJobs();
        main.IsRealIpUnknown.ShouldBeFalse("измерен — обычная строка с адресом");
        main.HasRealIp.ShouldBeTrue();

        service.Push(s => s.MoveTo(ConnectionState.Off, Time.GetUtcNow()) with { Exit = ExitInfo.Unknown });
        Dispatcher.UIThread.RunJobs();
        main.IsRealIpUnknown.ShouldBeFalse("выключено — адрес выше и есть реальный");
    }

    [AvaloniaFact]
    public void Hidden_ipv6_masks_letters_in_the_exit_and_real_addresses()
    {
        ScriptedService? service = null;
        var (_, shell) = Open(gateway: sp => service = new ScriptedService(Time,
            () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed));
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();
        const string ip = "2001:db8:abcd:efab:dead:beef:fade:cafe";
        service!.Push(s => s with { Exit = ExitInfo.Unknown with { Ip = ip, DirectIp = ip } });
        Dispatcher.UIThread.RunJobs();

        main.ToggleIpMaskCommand.Execute(null);

        main.WebIp.ShouldBe("****:***:****:****:****:****:****:****");
        main.RealIp.ShouldBe(main.WebIp);
        main.CanCopyIp.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Choosing_another_server_while_protected_reconnects_to_it()
    {
        var (_, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;
        await Connect(shell);

        var quick = main.QuickServers;
        quick.Count.ShouldBe(3);
        quick[0].IsCurrent.ShouldBeTrue();
        quick[1].Name.ShouldBe("Финляндия 01");
        // Подключение к новому серверу ждет задержку имитации — часы в тесте двигаем сами.
        var choose = quick[1].ChooseCommand.ExecuteAsync("demo-fi-01");
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connecting);
        main.ServerTitle.ShouldBe("Финляндия 01");

        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        await choose;
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        shell.Protection.Status.ServerId.ShouldBe("demo-fi-01");
    }

    [AvaloniaFact]
    public void Chip_press_opens_its_explanation_and_closes_the_other()
    {
        var (window, shell) = Open();
        var main = (MainPageViewModel)shell.CurrentPage!;

        main.Chips[1].ToggleCommand.Execute(null);
        main.SelectedChip!.Id.ShouldBe("dns");
        main.Chips[3].ToggleCommand.Execute(null);

        main.Chips.Count(c => c.IsSelected).ShouldBe(1);
        main.SelectedChip!.Id.ShouldBe("ks");
        Dispatcher.UIThread.RunJobs();
        Snapshot(window, "main-chip-info");
    }

    [AvaloniaTheory]
    [InlineData("ru", 440)]
    [InlineData("en", 760)]
    public void Last_content_on_each_page_scrolls_above_the_island(string language, int height)
    {
        var (window, shell) = Open();
        Loc.Instance.SetLanguage(language);
        window.Height = height;
        var island = window.GetVisualDescendants().OfType<IslandNav>().Single();
        string[] pages = [
            Pages.Home, Pages.Servers, Pages.Check, Pages.Settings, Pages.Protection, Pages.Core, Pages.Routing,
            Pages.Profiles, Pages.Backup, Pages.About, Pages.Network, Pages.Probe, Pages.Connections, Pages.Compare,
            Pages.Path, Pages.Layers, Pages.Events, Pages.Trouble, Pages.VpnPath, Pages.Problem,
        ];
        foreach (var page in pages)
        {
            shell.NavigateCommand.Execute(page);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            island.IsEffectivelyVisible.ShouldBeTrue(page);
            var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Classes.Contains("page") && v.IsEffectivelyVisible);
            scroll.ScrollToEnd();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var stack = scroll.Content.ShouldBeOfType<StackPanel>();
            var last = stack.Children.Last(c => c.IsEffectivelyVisible && c is not Border { Child: null } && c.Bounds.Height > 0);
            last.TranslatePoint(new Point(0, last.Bounds.Height), island)!.Value.Y.ShouldBeLessThanOrEqualTo(0d, page);
            last.TranslatePoint(new Point(0, last.Bounds.Height), scroll)!.Value.Y.ShouldBeGreaterThan(0d, page);
        }
    }

    [AvaloniaFact]
    public void Island_navigates_between_pages_and_marks_active_item()
    {
        var (window, shell) = Open();

        shell.NavigateCommand.Execute(Pages.Servers);
        Dispatcher.UIThread.RunJobs();

        shell.IsServers.ShouldBeTrue();
        shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>();
        Buttons(window).Single(b => b.Classes.Contains("active")).CommandParameter.ShouldBe("servers");

        shell.NavigateCommand.Execute(Pages.Home);
        shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();
    }

    [AvaloniaFact]
    public void Language_switch_updates_labels_at_once()
    {
        var (window, _) = Open();

        Loc.Instance.SetLanguage("en");
        Dispatcher.UIThread.RunJobs();

        Text(window, "StatusTitle").ShouldBe("IP exposed");
        Text(window, "StateLabel").ShouldBe("Off");
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        texts.ShouldContain("Settings");
        texts.ShouldContain("SITES SEE YOUR IP");
        texts.ShouldContain("demo");
        texts.ShouldNotContain("Настройки");
        Snapshot(window, "main-off-en");
    }

    [AvaloniaFact]
    public async Task Captive_pause_shows_the_countdown_and_resumes_by_the_banner_button()
    {
        var (window, shell) = Open();
        await Connect(shell);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        (await Service<ConnectionController>().PauseForCaptivePortalAsync()).ShouldBeTrue();
        WaitFor(() => shell.Protection.Status.IsPaused);

        Find<Border>(window, "PauseBanner").IsVisible.ShouldBeTrue();
        main.PauseLeft.ShouldBe("5:00");
        Text(window, "StatusTitle").ShouldBe("Защита на паузе");
        main.StatusSubtitle.ShouldBe("Вход в Wi-Fi отеля или кафе");
        main.HasTimer.ShouldBeFalse();
        main.CheckedText.ShouldBe("Проверки возобновятся после паузы");
        main.HasCheckAction.ShouldBeFalse();
        main.Chips.Select(c => c.Value).ShouldBe(["напрямую", "на паузе", "открыт", "на паузе"]);
        main.WebIp.ShouldBe("198.51.100.7", "в паузе сайты видят реальный IP");
        main.WebIpMeta.ShouldBe("Пауза для входа в Wi-Fi · ваш провайдер");
        main.RealIpState.ShouldBe("виден сайтам");
        shell.Protection.Tone.ShouldBe(Tone.Partial);
        shell.Protection.Label.ShouldBe("Пауза");
        shell.Protection.ActionText.ShouldBe("Вернуть защиту");

        Time.Advance(TimeSpan.FromSeconds(61));
        main.PauseLeft.ShouldBe("3:59");
        Snapshot(window, "main-paused");

        Press(window, "ResumeButton");
        WaitFor(() => !shell.Protection.Status.IsPaused);

        Find<Border>(window, "PauseBanner").IsVisible.ShouldBeFalse();
        shell.Protection.Status.State.ShouldBe(ConnectionState.Connected);
        main.Chips.Select(c => c.Value).ShouldBe(["через туннель", "применены", "нет обхода", "Kill Switch вкл"]);
    }

    [AvaloniaFact]
    public async Task Traffic_outside_vpn_is_shown_on_main_while_protected_and_opens_routing()
    {
        var (window, shell) = Open();
        var settings = Service<SettingsService>();
        settings.Update(s => s with
        {
            Routing = new RoutingSettings(
                RoutingMode.Split,
                [new BypassApp("/opt/game/game", "game")],
                [new DomainRule("example.com", RuleAction.Direct), new DomainRule("ads.example.net", RuleAction.Block)]),
        });
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();
        main.HasBypass.ShouldBeFalse("VPN выключен — полоса не нужна");

        await Connect(shell);
        Dispatcher.UIThread.RunJobs();
        Find<Button>(window, "BypassBanner").IsVisible.ShouldBeTrue();
        Text(window, "BypassText").ShouldBe("Внимание · программы и сайты из списков идут мимо VPN");
        Snapshot(window, "main-bypass");

        settings.Update(s => s with { Routing = s.Routing with { Rules = [new DomainRule("ads.example.net", RuleAction.Block)] } });
        Dispatcher.UIThread.RunJobs();
        Text(window, "BypassText").ShouldBe("Внимание · программы из списка идут мимо VPN", "блок — не обход");
        settings.Update(s => s with
        {
            Routing = s.Routing with { Apps = [new BypassApp("/opt/game/game", "game", IsEnabled: false)], Rules = [new DomainRule("example.com", RuleAction.Direct)] },
        });
        main.BypassText.ShouldBe("Внимание · сайты из списка идут мимо VPN", "выключенная программа идет через VPN");
        settings.Update(s => s with { Routing = s.Routing with { Mode = RoutingMode.AllTraffic } });
        main.HasBypass.ShouldBeFalse("в режиме «Весь трафик» мимо VPN ничего не идет");
        settings.Update(s => s with { Mode = ConnectionMode.Proxy, Routing = s.Routing with { Mode = RoutingMode.Split } });
        main.HasBypass.ShouldBeFalse("прокси и так покрывает не все — об этом говорит сам режим");
        settings.Update(s => s with { Mode = ConnectionMode.Vpn });

        main.HasBypass.ShouldBeTrue();
        (await Service<ConnectionController>().PauseForCaptivePortalAsync()).ShouldBeTrue();
        WaitFor(() => shell.Protection.Status.IsPaused);
        main.HasBypass.ShouldBeFalse("в паузе — своя полоса");
        await Service<ConnectionController>().ResumeAsync();
        WaitFor(() => !shell.Protection.Status.IsPaused);
        Dispatcher.UIThread.RunJobs();

        Press(window, "BypassBanner");
        shell.CurrentKey.ShouldBe(Pages.Routing);
    }

    [AvaloniaFact]
    public async Task Main_page_and_tray_show_the_server_protection_goes_through()
    {
        // Выбор сменили, а подключение идет через прежний сервер (окно другого пользователя, восстановление из копии):
        // карточка и трей — про сервер в работе, а не про выбранный.
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed));
        var store = Service<IServerStore>();
        store.Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Первый").Server!, LinkParser.Parse("trojan://pw-b@198.51.100.2:443#Второй").Server!], null);
        store.Choose(store.Servers.Single(s => s.Name == "Первый").Id);
        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        store.Choose(store.Servers.Single(s => s.Name == "Второй").Id);
        Dispatcher.UIThread.RunJobs();

        main.ServerTitle.ShouldBe("Первый");
        Service<TrayViewModel>().Header.ShouldEndWith("Первый");

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Off);
        main.ServerTitle.ShouldBe("Второй", "защита выключена — выбранный");
    }

    [AvaloniaFact]
    public async Task Reconnecting_offers_wifi_sign_in_on_the_main_page()
    {
        // Отель: сервер за порталом не отвечает, а служба переподключается без конца — вход в Wi-Fi прямо с главной.
        var service = default(ScriptedService);
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.User)
        {
            GrantsPause = true,
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);
        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        service!.Push(s => s.MoveTo(ConnectionState.Reconnecting, Time.GetUtcNow()));
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Reconnecting);
        Dispatcher.UIThread.RunJobs();
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        (main.HasCheckAction, main.CheckActionText).ShouldBe((true, "Вход в Wi-Fi"));
        Snapshot(window, "main-reconnecting");

        var open = main.CheckActionCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        shell.Overlay.Dialog.ShouldNotBeNull().SecondaryCommand.Execute(null);
        await open;
        WaitFor(() => shell.Protection.Status.IsPaused);

        (service.Pauses, main.HasCheckAction).ShouldBe((1, false), "на паузе кнопки нет — есть «Вернуть защиту»");
        Urls.Opened.ShouldBe([CaptivePortal.CheckPage]);
        Text(window, "StatusTitle").ShouldBe("Защита на паузе");
    }

    [AvaloniaFact]
    public async Task Split_mode_shows_all_traffic_as_partial_on_main_and_in_checks()
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            // Как служба в раздельном режиме с обходом: «Весь трафик» — частично.
            Outcome = c => c.MoveTo(ConnectionState.Connected, Time.GetUtcNow()) is var connected
                ? connected with { Protection = connected.Protection with { AllTraffic = CheckState.Warning } }
                : c,
            Checks = [new DiagnosticResult(DiagnosticCheck.AllTraffic, CheckState.Warning, "split")],
        });
        Service<SettingsService>().Update(s => s with
        {
            Routing = s.Routing with { Mode = RoutingMode.Split, Rules = [new DomainRule("example.com", RuleAction.Direct)] },
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        Dispatcher.UIThread.RunJobs();

        var chip = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>().Chips[0];
        (chip.Value, chip.Text).ShouldBe(("частично",
            "Программы и сайты из раздельного режима идут напрямую — мимо туннеля и блока при обрыве. Остальное — через туннель."),
            "в режиме VPN «частично» — раздельный режим, а не «только прокси»");

        shell.NavigateCommand.Execute(Pages.Check);
        var check = shell.CurrentPage.ShouldBeOfType<CheckPageViewModel>();
        WaitFor(() => !check.IsRunning);
        var row = check.Rows.Single(r => r.Check == DiagnosticCheck.AllTraffic);
        (row.Detail, row.ChipText).ShouldBe(("Исключения идут мимо туннеля", "Частично"));
    }

    [AvaloniaFact]
    public async Task A_measured_real_ip_leak_is_visible_on_main_and_in_checks()
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Outcome = c => c.MoveTo(ConnectionState.Connected, Time.GetUtcNow()) is var connected
                ? connected with
                {
                    Protection = connected.Protection with { AllTraffic = CheckState.Warning },
                    Exit = new ExitInfo("198.51.100.7", null, null, null, "198.51.100.7"),
                }
                : c,
            Checks = [new DiagnosticResult(DiagnosticCheck.AllTraffic, CheckState.Warning, "same_ip")],
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        Dispatcher.UIThread.RunJobs();
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        main.StatusTitle.ShouldBe("Реальный IP открыт");
        main.StatusSubtitle.ShouldBe("Проверка обнаружила трафик мимо туннеля");
        main.Tone.ShouldBe(Tone.Error);
        shell.Protection.Mark.ShouldBe("Icon.Mark.Alert");
        main.RealIpState.ShouldBe("виден сайтам");
        main.Chips[0].Value.ShouldBe("реальный IP открыт");
        main.Chips[0].Text.ShouldBe("Проверка обнаружила ваш реальный IP вне туннеля. Восстановите защиту и повторите проверку.");

        shell.NavigateCommand.Execute(Pages.Check);
        var check = shell.CurrentPage.ShouldBeOfType<CheckPageViewModel>();
        WaitFor(() => !check.IsRunning);
        var row = check.Rows.Single(r => r.Check == DiagnosticCheck.AllTraffic);
        (row.Detail, row.ChipText).ShouldBe(("Ваш IP виден вне туннеля", "IP открыт"));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Other_vpn_conflict_reports_actual_block_and_opens_its_details(bool blocked)
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Outcome = c => c.MoveTo(ConnectionState.Error, Time.GetUtcNow()) with
            {
                ErrorCode = ErrorCodes.OtherVpn,
                Protection = ProtectionChecks.For(blocked ? ConnectionState.Error : ConnectionState.Off),
            },
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Error);
        Dispatcher.UIThread.RunJobs();

        main.StatusTitle.ShouldBe("Работает другой VPN или прокси-клиент");
        main.WebIpMeta.ShouldBe(blocked ? "Трафик остановлен — утечки нет" : "Трафик не защищен Private Gateway");
        main.RealIpState.ShouldBe(blocked ? "скрыт" : "не защищен Private Gateway");
        main.CheckActionText.ShouldBe("Проверить");
        shell.Navigate(Pages.Home);
        await main.CheckActionCommand.ExecuteAsync(null);
        shell.CurrentKey.ShouldBe(Pages.Problem);
    }

    [AvaloniaFact]
    public async Task Unverified_firewall_never_claims_blocked_traffic_or_hidden_real_ip()
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Outcome = c => c.MoveTo(ConnectionState.Error, Time.GetUtcNow()) with
            {
                ErrorCode = ErrorCodes.KillSwitchFailed,
                Protection = ProtectionChecks.Paused,
                Exit = new ExitInfo(null, null, null, null, "198.51.100.7"),
            },
            Checks = [new DiagnosticResult(DiagnosticCheck.AllTraffic, CheckState.Warning, "firewall")],
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Error);
        Dispatcher.UIThread.RunJobs();
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        main.StatusSubtitle.ShouldBe("PGC-SVC-007 · защита не подтверждена, трафик может идти напрямую");
        main.WebIpMeta.ShouldBe("Защита не подтверждена");
        main.RealIpState.ShouldBe("защита не подтверждена");
        main.Chips[0].Value.ShouldBe("защита не подтверждена");

        shell.NavigateCommand.Execute(Pages.Check);
        var check = shell.CurrentPage.ShouldBeOfType<CheckPageViewModel>();
        WaitFor(() => !check.IsRunning);
        var row = check.Rows.Single(r => r.Check == DiagnosticCheck.AllTraffic);
        (row.Detail, row.ChipText).ShouldBe(("Правила защиты не подтверждены", "Нет гарантии"));
    }

    [AvaloniaTheory]
    [InlineData(true, CheckState.Ok, "IPv6 в туннеле", "через сервер", "Сервер открывает IPv6: сайты по IPv6 идут через туннель, как и по IPv4.",
        "Идет через туннель", "В туннеле")]
    [InlineData(false, CheckState.Warning, "IPv6 открыт", "мимо туннеля",
        "Сервер без IPv6, и IPv6 идет напрямую, мимо туннеля: сайты видят ваш адрес IPv6. Закроет его «Блокировать IPv6 вне туннеля» или блок при обрыве.",
        "Сайты видят ваш IPv6", "Открыт")]
    [InlineData(false, CheckState.Ok, "IPv6 закрыт", "нет обхода",
        "IPv6 закрыт: сервер без IPv6 или выбрано «Только IPv4» — трафик IPv6 не уйдет мимо туннеля.", "Заблокирован вне туннеля", "Закрыт")]
    public async Task Ipv6_chip_tells_tunneled_open_and_closed_apart(
        bool tunnel, CheckState state, string title, string value, string text, string detail, string chipText)
    {
        var reason = tunnel ? "tunnel" : state == CheckState.Warning ? "outside" : null;
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            // Как служба в режиме VPN: сервер открывает IPv6, или IPv6 идет мимо туннеля, или закрыт.
            Outcome = c => c.MoveTo(ConnectionState.Connected, Time.GetUtcNow()) is var connected
                ? connected with { Protection = connected.Protection with { Ipv6 = state, Ipv6Tunnel = tunnel } }
                : c,
            Checks = [new DiagnosticResult(DiagnosticCheck.Ipv6, state, reason)],
        });
        Service<SettingsService>().Update(s => s with { Mode = ConnectionMode.Vpn });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        Dispatcher.UIThread.RunJobs();

        var chip = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>().Chips[2];
        (chip.Title, chip.Value, chip.Text).ShouldBe((title, value, text));

        shell.NavigateCommand.Execute(Pages.Check);
        var check = shell.CurrentPage.ShouldBeOfType<CheckPageViewModel>();
        WaitFor(() => !check.IsRunning);
        var row = check.Rows.Single(r => r.Check == DiagnosticCheck.Ipv6);
        (row.Detail, row.ChipText).ShouldBe((detail, chipText));
    }

    [AvaloniaTheory]
    [InlineData(false, "lan_dns",
        "Роутер может видеть запросы DNS", "Видны роутеру")]
    [InlineData(true, "own_dns",
        "Запросы идут к вашему DNS в сети", "Свой DNS")]
    [InlineData(null, "ipv6_dns",
        "Провайдер может видеть запросы IPv6", "Видны провайдеру")]
    [InlineData(false, "dns_open",
        "Запрос DNS прошел мимо туннеля", "Прямой ответ", true)]
    public async Task Dns_policy_does_not_infer_a_service_reason_from_fresh_settings(
        bool? ownDns, string reason, string detail, string chipText, bool closedBySettings = false)
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            // Как служба в режиме VPN: DNS мимо туннеля — к роутеру разрешенной локальной сети или к своему DNS в сети.
            Outcome = c => c.MoveTo(ConnectionState.Connected, Time.GetUtcNow()) is var connected
                ? connected with { Protection = connected.Protection with { Dns = CheckState.Warning } }
                : c,
            Checks = [new DiagnosticResult(DiagnosticCheck.Dns, CheckState.Warning, reason)],
        });
        Service<SettingsService>().Update(s => s with
        {
            Mode = ConnectionMode.Vpn,
            // Настройки DNS мимо туннеля не открывают (замер службы нашел снятые правила) — или открывают, как сказано.
            Protection = closedBySettings ? s.Protection with { AllowLan = true, BlockOutsideDns = true } : ownDns switch
            {
                true => s.Protection with { Dns = DnsChoice.Custom, CustomDns = "192.168.1.53" },
                false => s.Protection with { AllowLan = true, BlockOutsideDns = false },
                null => s.Protection with { BlockIpv6 = false, BlockOutsideDns = false },
            },
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        Dispatcher.UIThread.RunJobs();

        var chip = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>().Chips[1];
        (chip.Title, chip.Value).ShouldBe(("Правила DNS", "есть замечания"));
        chip.Text.ShouldStartWith("В защите DNS есть ограничения или замечания.");

        // Выбрали другую настройку: это не объясняет старый Warning и не меняет причину уже полученного снимка.
        Service<SettingsService>().Update(s => s with { Protection = ProtectionSettings.Default with { Dns = DnsChoice.Quad9Doh } });
        Dispatcher.UIThread.RunJobs();
        (chip.Title, chip.Value).ShouldBe(("Правила DNS", "есть замечания"));
        chip.Text.ShouldContain("свежий выбор в настройках не подтверждает применение");

        shell.NavigateCommand.Execute(Pages.Check);
        var check = shell.CurrentPage.ShouldBeOfType<CheckPageViewModel>();
        WaitFor(() => !check.IsRunning);
        var row = check.Rows.Single(r => r.Check == DiagnosticCheck.Dns);
        (row.Detail, row.ChipText).ShouldBe((detail, chipText));
    }

    [AvaloniaFact]
    public async Task Check_button_comes_back_even_if_the_service_sends_no_check_time()
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed));
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);
        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        await main.CheckActionCommand.ExecuteAsync(null);

        main.IsChecking.ShouldBeFalse("проверка закончилась — «Проверяем…» не висит");
        main.HasCheckAction.ShouldBeTrue();
    }

    [AvaloniaFact]
    public async Task Refresh_servers_on_the_main_screen_spins_only_the_arrow()
    {
        // Просьба пользователя 2026-11-01: кнопка в строке сервера не меняется — ни фон, ни прозрачность, ни размер при нажатии;
        // крутится только стрелка, как в разделе «Серверы».
        var (window, shell) = Open();
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();
        var button = Find<Button>(window, "RefreshServers");
        var icon = button.GetVisualDescendants().OfType<Icon>().Single();
        var background = button.Background;

        var refresh = main.RefreshServersCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        main.IsRefreshing.ShouldBeTrue();
        icon.Classes.ShouldContain("spin");
        (button.IsEffectivelyEnabled, button.Opacity, button.Background).ShouldBe((true, 1d, background));
        button.Classes.ShouldContain("steady", "при нажатии не сжимается");

        Time.Advance(DemoServerCatalog.RefreshDelay);
        await refresh;
        WaitFor(() => !main.IsRefreshing);

        icon.Classes.ShouldNotContain("spin");
        shell.Toast.Text.ShouldStartWith("Проверка серверов завершена");
    }

    [AvaloniaFact]
    public async Task A_failed_main_screen_refresh_does_not_claim_the_saved_ping_was_checked()
    {
        var (window, shell) = Open(demo: false,
            gateway: _ => new ScriptedService(Time, () => AppSettings.Default, ServiceKind.Installed));
        Service<IServerStore>().Add([LinkParser.Parse("trojan://fake-secret@192.0.2.10:443#Проверка").Server!], null);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        await main.RefreshServersCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        main.IsRefreshing.ShouldBeFalse();
        shell.Toast.Text.ShouldBe(Loc.Instance["server.refreshed.noPing"]);
        window.IsVisible.ShouldBeTrue();
    }

    [AvaloniaFact]
    public async Task Check_button_comes_back_only_when_the_check_request_is_over_and_never_gray()
    {
        // Просьба пользователя 2026-11-01: результат проверки приходит в состоянии раньше ответа вызова, и «Проверить»
        // успевала показаться недоступной — с серым фоном.
        ScriptedService? service = null;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed));
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);
        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();
        var reply = new TaskCompletionSource();
        service!.ChecksReply = reply;
        Time.Advance(TimeSpan.FromMinutes(1));

        var running = main.CheckActionCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        main.CheckedText.ShouldBe("Проверено только что", "результат пришел");
        main.HasCheckAction.ShouldBeFalse("запрос еще идет — кнопки нет, а не серая");

        reply.SetResult();
        await running;
        Dispatcher.UIThread.RunJobs();

        main.HasCheckAction.ShouldBeTrue();
        var button = Find<Button>(window, "CheckAction");
        button.IsEffectivelyEnabled.ShouldBeTrue("возвращается сразу доступной");

        // Недоступная кнопка-надпись — без серой заливки темы, текст серым макета.
        button.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();
        var presenter = button.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
        presenter.Background.ShouldBe(button.Background, "фон — свой, без серого");
        presenter.Foreground.ShouldBe(window.FindResource("PgBrush.Text.Muted"));
        button.IsEnabled = true;
    }

    [AvaloniaFact]
    public async Task Proxy_mode_is_amber_and_says_what_is_not_protected()
    {
        var (window, shell) = Open();
        Service<IExternalProxyStore>().Save(new ExternalProxySettings(Host: "proxy.example.com", Port: 8080), string.Empty, string.Empty);
        Service<SettingsService>().Update(s => s with { Mode = ConnectionMode.Proxy });
        await Connect(shell);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        Text(window, "StatusTitle").ShouldBe("Прокси включен");
        main.StatusSubtitle.ShouldBe("Только приложения с прокси; DNS системы отдельно. Разрешенные исключения сайтов и локальной сети могут идти напрямую.");
        main.Chips.Select(c => c.Value).ShouldBe(["только прокси", "только прокси", "не контролируется", "недоступен"]);
        main.CheckedText.ShouldBe("Блок при обрыве в режиме прокси недоступен");
        main.HasCheckAction.ShouldBeTrue();
        main.WebIpMeta.ShouldEndWith("только для программ через прокси");
        (main.PingText, main.DownText, main.UpText).ShouldBe(("42", "—", "—"),
            "пинг — через сервер, а скорость в режиме прокси служба не считает: «0,0» был бы неправдой");
        (shell.Protection.Tone, shell.Protection.Label, shell.Protection.Mark).ShouldBe((Tone.Partial, "Прокси", "Icon.Mark.Alert"));
        main.HasBypass.ShouldBeFalse();
        Snapshot(window, "main-proxy");

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Off);
        Text(window, "StatusTitle").ShouldNotBe("Прокси включен");
    }

    [AvaloniaTheory]
    [InlineData(ConnectionMode.Vpn, false, "PGC-SVC-002 · трафик заблокирован")]
    [InlineData(ConnectionMode.Proxy, false, "PGC-SVC-002 · прокси остановлен")]
    [InlineData(ConnectionMode.Vpn, true, "PGC-SVC-002 · защиты нет, трафик идет напрямую")]
    public async Task Error_says_whether_traffic_is_blocked(ConnectionMode mode, bool unprotected, string subtitle)
    {
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Outcome = connecting => (connecting with { ErrorCode = ErrorCodes.CoreFailed }).MoveTo(ConnectionState.Error, Time.GetUtcNow()) is var error
                && unprotected
                ? error with { Protection = ProtectionChecks.For(ConnectionState.Off) }
                : error,
        });
        Service<SettingsService>().Update(s => s with { Mode = mode });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);
        if (mode == ConnectionMode.Proxy)
        {
            Service<IExternalProxyStore>().Save(new ExternalProxySettings(Host: "proxy.example.com", Port: 8080), string.Empty, string.Empty);
        }

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Error);

        shell.CurrentPage.ShouldBeOfType<MainPageViewModel>().StatusSubtitle.ShouldBe(subtitle);
        shell.CurrentKey.ShouldBe(Pages.Home, "ошибка ядра — не экран ошибки службы");
    }

    [AvaloniaTheory]
    [InlineData(true, ErrorCodes.ServerNotFound, "PGC-NET-002 · строгий режим: без VPN сеть закрыта", Pages.Home)]
    [InlineData(false, ErrorCodes.ServerNotFound, "PGC-NET-002 · под блоком адрес не найти: отключите защиту", Pages.Home)]
    [InlineData(false, ErrorCodes.UnsupportedServer, "PGC-SVC-005 · трафик заблокирован", Pages.Home)]
    [InlineData(true, ErrorCodes.OtherVpn, "PGC-NET-010 · строгий режим: без VPN сеть закрыта", Pages.Problem)]
    public async Task Refusal_that_keeps_the_block_is_shown_with_its_reason(bool strict, string code, string subtitle, string page)
    {
        // Строгий режим, загрузка и блок при обрыве: отказ в подключении сеть не открывает — «Блокировка» с причиной.
        var (_, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Outcome = connecting => connecting.MoveTo(ConnectionState.Blocked, Time.GetUtcNow()) with { StrictBlock = strict, ErrorCode = code },
        });
        Service<IServerStore>().Add([LinkParser.Parse("trojan://pw-a@198.51.100.1:443#Мой").Server!], null);
        var main = shell.CurrentPage.ShouldBeOfType<MainPageViewModel>();

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => shell.Protection.Status.ErrorCode == code);

        main.StatusSubtitle.ShouldBe(subtitle);
        WaitFor(() => shell.CurrentKey == page);
    }

    [AvaloniaFact]
    public async Task Shield_during_the_pause_brings_protection_back_instead_of_turning_it_off()
    {
        var (_, shell) = Open();
        await Connect(shell);
        await Service<ConnectionController>().PauseForCaptivePortalAsync();
        WaitFor(() => shell.Protection.Status.IsPaused);

        await shell.Protection.ToggleCommand.ExecuteAsync(null);
        WaitFor(() => !shell.Protection.Status.IsPaused);

        shell.Protection.Status.State.ShouldBe(ConnectionState.Connected);
        shell.Protection.Tone.ShouldBe(Tone.Connected);
    }

    [AvaloniaFact]
    public async Task Pause_ends_by_itself_after_five_minutes()
    {
        var (window, shell) = Open();
        await Connect(shell);
        await Service<ConnectionController>().PauseForCaptivePortalAsync();
        WaitFor(() => shell.Protection.Status.IsPaused);

        Time.Advance(ConnectionController.CaptivePause);
        WaitFor(() => !shell.Protection.Status.IsPaused);

        Find<Border>(window, "PauseBanner").IsVisible.ShouldBeFalse();
    }
}
