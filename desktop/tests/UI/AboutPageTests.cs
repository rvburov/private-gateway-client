using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PrivateGateway.Client.Application.Account;
using PrivateGateway.Client.Application.Connection;
using PrivateGateway.Client.Application.Settings;
using PrivateGateway.Client.Application.Updates;
using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Account;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Core.Updates;
using PrivateGateway.Client.UI.Services;
using PrivateGateway.Client.UI.ViewModels;
using PrivateGateway.Client.UI.Views;

namespace PrivateGateway.Client.Tests.UI;

/// <summary>«О программе» (доска 15); снимок — для сверки с docs/design/screens/15-about.png.</summary>
public sealed class AboutPageTests : WindowHarness
{
    [AvaloniaFact]
    public void An_old_service_does_not_offer_the_current_window_version_as_an_update()
    {
        var (window, page, _) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), AppInfo.Version) { Installable = true });

        page.Update.ShouldBe(UpdateView.UpToDate);
        Find<Button>(window, "UpdateNow").IsEffectivelyVisible.ShouldBeFalse();
        Text(window, "UpdatesText").ShouldNotBeNull().ShouldContain("У вас последняя версия " + AppInfo.Version);
    }

    [AvaloniaFact]
    public void Shows_the_version_honest_component_states_and_privacy()
    {
        var (window, shell, _) = OpenAbout();

        shell.IsSettings.ShouldBeTrue();
        Text(window, "VersionLine").ShouldBe($"Версия {AppInfo.Version} · {AppInfo.OsVersion} · {AppInfo.Architecture}");
        // На Linux — название дистрибутива: «Ubuntu 24.04 LTS».
        AppInfo.OsVersion.ShouldStartWith(OperatingSystem.IsLinux() ? string.Empty : AppInfo.OsName);
        AppInfo.OsVersion.ShouldNotBeNullOrWhiteSpace();
        Text(window, "ClientVersion").ShouldBe(AppInfo.Version);
        Text(window, "ServiceState").ShouldBe("имитация, демо-режим");
        Text(window, "AboutXray").ShouldBe("не установлено");
        Text(window, "AboutSecondCore").ShouldBe("не установлено");
        Text(window, "TunDriver").ShouldBe("не установлен", "без sing-box нет и TUN");
        window.GetVisualDescendants().OfType<Button>().ShouldNotContain(b => b.Name == "ChannelChoice", "выбора канала нет, пока сайт не выпускает беты");
        Text(window, "UpdatesText").ShouldBe("В демо-режиме обновления не проверяются.", "имитация в сеть не ходит — так и сказано");
        Find<Button>(window, "CheckUpdatesNow").IsEffectivelyVisible.ShouldBeFalse();
        Snapshot(window, "about");
    }

    [AvaloniaFact]
    public void Signed_update_the_service_cannot_install_is_downloaded_from_the_site_and_waits_for_later()
    {
        // Переносимый архив без установленной службы: «Скачать на сайте» ведет на загрузки, а не на заметки манифеста.
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0",
            ["Быстрее переподключение после сна", "Новые правила маршрутизации по сайтам", "Исправления в проверке утечек DNS"],
            new Uri("https://example.org/notes/99.0.0")));

        service.UpdateChecks.ShouldBe([(UpdateChannel.Stable, false)], "открыли «О программе» — спросили службу");
        Text(window, "UpdatesTitle").ShouldBe("Доступно обновление 99.0.0");
        page.UpdateHighlights.Count.ShouldBe(3);
        Find<TextBlock>(window, "UpdateSigned").IsEffectivelyVisible.ShouldBeTrue("подпись манифеста проверила служба");
        Find<TextBlock>(window, "UpdatesText").IsEffectivelyVisible.ShouldBeFalse();
        Snapshot(window, "about-update");

        Find<Button>(window, "UpdateNow").Content.ShouldBe("Скачать на сайте", "служба сама его не поставит — программа не из установщика");
        Press(window, "UpdateNow");
        Dispatcher.UIThread.RunJobs();
        Urls.Opened.ShouldBe([new Uri("https://private-gateway.duckdns.org/downloads")]);
        service.Downloads.ShouldBeEmpty("качает пользователь на сайте, не служба");

        Press(window, "PostponeUpdate");
        Dispatcher.UIThread.RunJobs();
        Text(window, "UpdatesTitle").ShouldBe("Обновления");
        Text(window, "UpdatesText").ShouldBe("Доступна версия 99.0.0", "«Позже» сворачивает, но не прячет");
        Press(window, "ShowUpdate");
        Dispatcher.UIThread.RunJobs();
        page.IsUpdateAvailable.ShouldBeTrue();
    }

    [AvaloniaFact]
    public void Update_now_downloads_with_progress_and_restarts_the_window_after_the_installer()
    {
        var gate = new TaskCompletionSource();
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0", ["Быстрее переподключение после сна"],
            new Uri("https://private-gateway.duckdns.org/downloads"))
        { Installable = true });
        Service<SettingsService>().Update(s => s with { KillSwitch = true });
        service.Download = [new UpdateProgress(0, 30_093_312), new UpdateProgress(19_293_798, 30_093_312), new UpdateProgress(30_093_312, 30_093_312, Ready: true)];
        service.DownloadGate = gate.Task;
        Find<Button>(window, "UpdateNow").Content.ShouldBe("Обновить сейчас");

        Press(window, "UpdateNow");
        WaitFor(() => page.UpdateFraction > 0.6);

        Text(window, "UpdatesTitle").ShouldBe("Загружаем 99.0.0");
        Text(window, "UpdateBadge").ShouldBe("Загрузка");
        Text(window, "UpdateProgress").ShouldBe("18,4 из 28,7 МБ", "защита выключена — загрузка не обещает работающий VPN");
        Find<Button>(window, "UpdateNow").IsEnabled.ShouldBeFalse("пока качается, второй раз не начать");
        Find<Button>(window, "PostponeUpdate").IsEffectivelyVisible.ShouldBeFalse();
        Snapshot(window, "about-update-loading");

        gate.SetResult();
        WaitFor(() => page.IsUpdateReady);
        Text(window, "UpdatesTitle").ShouldBe("Обновление готово");
        Text(window, "UpdateBadge").ShouldBe("Готово");
        Text(window, "UpdateProgress").ShouldStartWith("Установится при перезапуске клиента; блок при обрыве");
        Find<Button>(window, "UpdateNow").Content.ShouldBe("Перезапустить клиент");
        Snapshot(window, "about-update-ready");

        Press(window, "UpdateNow");
        WaitFor(() => Relauncher.Pids.Count > 0);
        Relauncher.Pids.ShouldBe([4242], "окно откроется заново после установщика, которого запустила служба");
    }

    [AvaloniaFact]
    public void Download_progress_tracks_the_actual_vpn_state_instead_of_the_settings()
    {
        var gate = new TaskCompletionSource();
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true });
        service.Download = [new UpdateProgress(19_293_798, 30_093_312), new UpdateProgress(30_093_312, 30_093_312, Ready: true)];
        service.DownloadGate = gate.Task;
        Press(window, "UpdateNow");
        WaitFor(() => page.UpdateFraction > 0.6);
        var connected = service.Status with { State = ConnectionState.Connected, Mode = ConnectionMode.Vpn };
        service.Push(_ => connected);
        Dispatcher.UIThread.RunJobs();
        Text(window, "UpdateProgress").ShouldBe("18,4 из 28,7 МБ · VPN продолжает работать");

        foreach (var status in new[]
        {
            connected with { State = ConnectionState.Off },
            connected with { State = ConnectionState.Reconnecting },
            connected with { Mode = ConnectionMode.Proxy },
            connected with { CaptivePauseUntil = Time.GetUtcNow().AddMinutes(5) },
            connected with { NetworkUnavailable = true },
        })
        {
            service.Push(_ => status);
            Dispatcher.UIThread.RunJobs();
            Text(window, "UpdateProgress").ShouldBe("18,4 из 28,7 МБ", "неподтвержденная работа VPN не обещается");
        }

        gate.SetResult();
        WaitFor(() => page.IsUpdateReady);
    }

    [AvaloniaFact]
    public void Previous_version_is_rolled_back_to_through_the_same_card()
    {
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.UpToDate, Time.GetUtcNow()) { Rollback = "0.1.0" });
        service.Download = [new UpdateProgress(0, 30_093_312), new UpdateProgress(30_093_312, 30_093_312, Ready: true)];

        Text(window, "UpdatesText").ShouldBe($"У вас последняя версия {AppInfo.Version} · проверено в 15:42");
        Text(window, "RollbackText").ShouldBe("Прежняя версия 0.1.0 — служба вернет ее сама. После отката эту версию больше не предложим, только более новую.");
        Find<Button>(window, "RollBack").Content.ShouldBe("Откатить на 0.1.0");
        Find<Button>(window, "UpdateNow").IsEffectivelyVisible.ShouldBeFalse("обновления нет — главной кнопки нет");
        Snapshot(window, "about-rollback");

        Press(window, "RollBack");
        WaitFor(() => page.IsUpdateReady);

        service.Downloads.ShouldBe(["0.1.0"]);
        Text(window, "UpdatesTitle").ShouldBe("Откат на 0.1.0 готов");
        Text(window, "UpdateProgress").ShouldStartWith("Установится при перезапуске клиента");
        Find<TextBlock>(window, "UpdatesText").IsEffectivelyVisible.ShouldBeFalse();
        Find<Button>(window, "RollBack").IsEffectivelyVisible.ShouldBeFalse("откат уже идет");
        Find<Button>(window, "UpdateNow").Content.ShouldBe("Перезапустить клиент", "служба откатывает сама — не «Скачать на сайте»");

        Press(window, "UpdateNow");
        WaitFor(() => Relauncher.Pids.Count > 0);
        service.Installs.ShouldBe(["0.1.0"]);
    }

    [AvaloniaFact]
    public void Update_card_promises_a_way_back_only_when_the_service_has_one()
    {
        var (window, page, _) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true, ReturnTo = "0.1.0" });

        Text(window, "UpdateSigned").ShouldBe("Подпись проверена · можно откатить на 0.1.0");
        page.CanRollBack.ShouldBeFalse();

        var (other, _, _) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true });
        Text(other, "UpdateSigned").ShouldBe("Подпись проверена");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Waiting_and_verifying_are_visible_and_cannot_start_another_download(bool verifying)
    {
        const long total = 100 * 1024 * 1024;
        var gate = new TaskCompletionSource();
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true });
        service.Download =
        [
            new UpdateProgress(verifying ? total : total / 2, total) { Phase = verifying ? UpdateTransferPhase.Verifying : UpdateTransferPhase.Waiting, Retryable = !verifying },
            new UpdateProgress(total, total, Ready: true),
        ];
        service.DownloadGate = gate.Task;
        Press(window, "UpdateNow");
        WaitFor(() => page.UpdateBadge == (verifying ? "Проверка" : "Ожидание"));

        Text(window, "UpdatesTitle").ShouldBe(verifying ? "Проверяем файл" : "Повторная попытка");
        Text(window, "UpdateProgress").ShouldNotBeNull().ShouldContain(verifying ? "Проверяем размер" : "скачанная часть сохранена");
        Find<Button>(window, "UpdateNow").IsEnabled.ShouldBeFalse();
        page.IsUpdateReady.ShouldBeFalse("полученные байты еще не означают проверенный пакет");
        Snapshot(window, verifying ? "about-update-verifying" : "about-update-waiting");

        gate.SetResult();
        WaitFor(() => page.IsUpdateReady);
    }

    [AvaloniaFact]
    public void Paused_download_keeps_progress_and_offers_resume()
    {
        const long total = 100 * 1024 * 1024;
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true });
        service.Download = [new UpdateProgress(total / 2, total, Error: "нет связи") { Retryable = true }];
        Press(window, "UpdateNow");
        WaitFor(() => page.HasUpdateError);

        Find<Button>(window, "UpdateNow").Content.ShouldBe("Продолжить загрузку");
        Text(window, "UpdatesTitle").ShouldBe("Загрузка приостановлена");
        Text(window, "UpdateBadge").ShouldBe("Пауза");
        Find<Button>(window, "UpdateNow").IsEnabled.ShouldBeTrue();
        page.ShowUpdateProgress.ShouldBeTrue();
        page.UpdateFraction.ShouldBe(0.5);
        Text(window, "UpdateError").ShouldStartWith("Загрузка приостановлена. Скачанная часть сохранена");
        service.Installs.ShouldBeEmpty();
        Snapshot(window, "about-update-paused");
    }

    [AvaloniaFact]
    public void A_verified_package_is_restored_as_ready_without_downloading_or_installing()
    {
        const long total = 100 * 1024 * 1024;
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true });
        service.PendingUpdate = new PendingUpdate(service.Update!, new UpdateProgress(total, total, Ready: true));
        var restore = Service<UpdateWatcher>().RestoreAsync();
        WaitFor(() => restore.IsCompleted && page.IsUpdateReady);

        Find<Button>(window, "UpdateNow").Content.ShouldBe("Перезапустить клиент");
        service.Downloads.ShouldBeEmpty();
        service.Installs.ShouldBeEmpty();
        Snapshot(window, "about-update-restored-ready");
    }

    [AvaloniaFact]
    public void Failed_download_and_install_say_so_and_retry()
    {
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true });
        Service<SettingsService>().Update(s => s with { KillSwitch = false });
        service.Download = [new UpdateProgress(0, 100, Error: "SHA-256 не сходится")];

        Press(window, "UpdateNow");
        WaitFor(() => page.HasUpdateError);
        Text(window, "UpdateError").ShouldStartWith("Загрузить обновление не удалось");
        Find<Button>(window, "UpdateNow").Content.ShouldBe("Повторить");

        service.Download = [new UpdateProgress(100, 100, Ready: true)];
        Press(window, "UpdateNow");
        WaitFor(() => page.IsUpdateReady);
        Text(window, "UpdateProgress").ShouldStartWith("Установится при перезапуске клиента. Блок при обрыве выключен",
            customMessage: "без блока при обрыве — честно, что на время замены службы защиты нет");

        service.Installer = null;
        Press(window, "UpdateNow");
        WaitFor(() => page.HasUpdateError);
        Text(window, "UpdateError").ShouldStartWith("Поставить обновление не удалось");
        Relauncher.Pids.ShouldBeEmpty("установщик не запущен — окно не закрывается");
        Find<Button>(window, "UpdateNow").Content.ShouldBe("Повторить");
    }

    [AvaloniaFact]
    public void Latest_version_unsigned_and_failed_checks_say_so_and_check_again_past_the_cache()
    {
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.UpToDate, Time.GetUtcNow()));

        Text(window, "UpdatesText").ShouldBe($"У вас последняя версия {AppInfo.Version} · проверено в 15:42");
        Press(window, "CheckUpdatesNow");
        Dispatcher.UIThread.RunJobs();
        service.UpdateChecks.Last().ShouldBe((UpdateChannel.Stable, true), "кнопка «Проверить сейчас» — мимо памяти службы");

        service.Update = new UpdateOffer(UpdateState.NotSigned, Time.GetUtcNow());
        page.CheckUpdatesNowCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Text(window, "UpdatesText").ShouldStartWith("Проверять и ставить обновления программа начнет с первого подписанного выпуска");
        Find<Button>(window, "CheckUpdatesNow").IsEffectivelyVisible.ShouldBeFalse("без ключа подписи проверять нечего");

        service.Update = new UpdateOffer(UpdateState.Failed, Time.GetUtcNow());
        page.CheckUpdatesNowCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Text(window, "UpdatesText").ShouldStartWith("Проверить обновления не удалось");
        Find<Button>(window, "CheckUpdatesNow").IsEffectivelyVisible.ShouldBeTrue();

        service.Update = null;
        page.CheckUpdatesNowCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Text(window, "UpdatesText").ShouldStartWith("Проверить обновления не удалось", customMessage: "служба без CheckForUpdate (старая) — тоже неудача");
    }

    [AvaloniaFact]
    public void Signed_in_window_gives_the_service_the_site_feed_and_a_fresh_one_for_the_download()
    {
        var (window, page, service) = OpenAboutWith(new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true }, account: true);
        service.Download = [new UpdateProgress(100, 100, Ready: true)];

        AccountApi.Updates.ShouldBe([(FakeAccountApi.SavedToken, DevicePlatform.Current, UpdateChannel.Stable)], "ленту окно берет своим входом");
        service.UpdateFeeds.ShouldHaveSingleItem().ShouldBe(AccountApi.Feed, "и передает службе как есть");
        Text(window, "UpdatesTitle").ShouldBe("Доступно обновление 99.0.0");

        AccountApi.Feed = "{\"releases\":[{\"version\":\"99.0.0\"}]}"u8.ToArray();
        Press(window, "UpdateNow");
        WaitFor(() => page.IsUpdateReady);

        AccountApi.Updates.Count.ShouldBe(2, "билеты на файлы живут 30 минут — перед загрузкой лента заново");
        service.DownloadFeeds.ShouldHaveSingleItem().ShouldBe(AccountApi.Feed);
    }

    [AvaloniaFact]
    public void Site_that_gives_no_feed_is_a_failed_check_and_the_service_is_not_asked()
    {
        AccountApi.UpdatesFailure = AccountFailure.Server;
        var (window, _, service) = OpenAboutWith(new UpdateOffer(UpdateState.UpToDate, Time.GetUtcNow()), account: true);

        service.UpdateChecks.ShouldBeEmpty("без ленты службе проверять нечего");
        Text(window, "UpdatesText").ShouldStartWith("Проверить обновления не удалось");
        Find<Button>(window, "CheckUpdatesNow").IsEffectivelyVisible.ShouldBeTrue();

        AccountApi.UpdatesFailure = null;
        Press(window, "CheckUpdatesNow");
        WaitFor(() => service.UpdateChecks.Count == 1);
        Text(window, "UpdatesText").ShouldBe($"У вас последняя версия {AppInfo.Version} · проверено в 15:42");
    }

    [AvaloniaFact]
    public void Without_sign_in_updates_are_not_checked_and_signing_in_checks_them_at_once()
    {
        ScriptedService? service = null;
        var (_, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Update = new UpdateOffer(UpdateState.Available, Time.GetUtcNow(), "99.0.0") { Installable = true },
        }, account: true);
        var updates = Service<UpdateWatcher>();
        updates.Start();
        shell.CurrentKey.ShouldBe(Pages.Login);

        _ = updates.CheckAsync(force: true);
        Dispatcher.UIThread.RunJobs();

        (AccountApi.Updates.Count, service!.UpdateChecks.Count).ShouldBe((0, 0), "входа нет — ни сайт, ни служба не спрашиваются");
        updates.Offer!.State.ShouldBe(UpdateState.NoFeed);

        _ = Service<AccountService>().SignInAsync(FakeAccountApi.Email, "pw", null, null);
        WaitFor(() => service.UpdateChecks.Count == 1);
        service.UpdateFeeds.ShouldHaveSingleItem().ShouldBe(AccountApi.Feed, "вошли — проверка сразу, с лентой этого входа");
        AccountApi.Updates.ShouldHaveSingleItem().Token.ShouldBe(FakeAccountApi.IssuedToken);
        updates.Offer!.Version.ShouldBe("99.0.0");
    }

    [AvaloniaFact]
    public void Service_without_a_feed_asks_to_sign_in()
    {
        var (window, _, _) = OpenAboutWith(new UpdateOffer(UpdateState.NoFeed, Time.GetUtcNow()));

        Text(window, "UpdatesText").ShouldBe("Войдите в аккаунт, чтобы проверять обновления.");
        Find<Button>(window, "CheckUpdatesNow").IsEffectivelyVisible.ShouldBeFalse("без входа проверять нечем");
        Find<Button>(window, "UpdateNow").IsEffectivelyVisible.ShouldBeFalse();
        Snapshot(window, "about-sign-in");
    }

    [AvaloniaFact]
    public void Without_automatic_checks_the_window_asks_only_by_the_button()
    {
        ScriptedService? service = null;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Update = new UpdateOffer(UpdateState.UpToDate, Time.GetUtcNow()),
        });
        Service<SettingsService>().Update(s => s with { CheckUpdates = false });
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();

        service!.UpdateChecks.ShouldBeEmpty("«Проверять сами» выключено — окно за обновлениями в сеть не ходит");
        Text(window, "UpdatesText").ShouldStartWith("Программа сама не проверяет обновления");
        Find<ToggleButton>(window, "CheckUpdatesToggle").IsChecked.ShouldBe(false);

        Press(window, "CheckUpdatesNow");
        Dispatcher.UIThread.RunJobs();
        service.UpdateChecks.ShouldBe([(UpdateChannel.Stable, true)]);

        Find<ToggleButton>(window, "CheckUpdatesToggle").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Service<SettingsService>().Current.CheckUpdates.ShouldBeTrue();
    }

    [AvaloniaFact]
    public void Links_open_licenses_privacy_and_the_check_screen()
    {
        var (window, shell, _) = OpenAbout();

        Press(window, "LicensesLink");
        var licenses = shell.Overlay.Sheet.ShouldBeOfType<AboutSheetViewModel>();
        licenses.Title.ShouldBe("Лицензии открытых компонентов");
        licenses.Components.ShouldContain(c => c.Name == "Avalonia" && c.Label == "MIT");
        licenses.Components.ShouldContain(c => c.Name == "SQLite" && c.Label == "Public domain", "непонятный людям SPDX — подписью");
        Dispatcher.UIThread.RunJobs();
        Snapshot(window, "about-licenses");
        // Список длиннее листа и прокручивается, но полосы прокрутки нет: она закрывала правую колонку с лицензиями.
        var scroll = Find<ScrollViewer>(window, "SheetScroll");
        scroll.VerticalScrollBarVisibility.ShouldBe(ScrollBarVisibility.Hidden);
        scroll.Extent.Height.ShouldBeGreaterThan(scroll.Viewport.Height);
        scroll.GetVisualDescendants().OfType<ScrollBar>().ShouldAllBe(bar => !bar.IsVisible);
        licenses.CloseCommand.Execute(null);

        Press(window, "PrivacyLink");
        var privacy = shell.Overlay.Sheet.ShouldBeOfType<AboutSheetViewModel>();
        (privacy.Title, privacy.HasComponents).ShouldBe(("Политика конфиденциальности", false));
        privacy.Text.ShouldContain("не собирает телеметрию");
        privacy.CloseCommand.Execute(null);

        Press(window, "ReportLink");
        Dispatcher.UIThread.RunJobs();
        shell.CurrentKey.ShouldBe(Pages.Check, "отчет для поддержки — на экране «Проверка»");
    }

    [AvaloniaFact]
    public void Installed_service_that_does_not_answer_says_so_and_is_reinstalled_from_here()
    {
        // У пользователя на Windows: «Служба — работает», ядра «не установлено» — и ни слова почему.
        ScriptedService? service = null;
        Installer.IsAvailable = true;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed));
        Installer.OnInstalled = () => service!.Details = new ServiceDetails(AppInfo.Version, ContractMapping.ApiVersion, [new CoreDetails("xray", "26.10.21", true)])
        {
            Build = AppInfo.Build,
        };
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>();

        page.ServiceNotice.ShouldStartWith("Служба установлена, но окну не отвечает");
        Find<Button>(window, "UpdateService").Content.ShouldBe("Переустановить службу");
        Find<Button>(window, "UpdateService").IsEffectivelyVisible.ShouldBeTrue();

        Press(window, "UpdateService");
        Dispatcher.UIThread.RunJobs();

        Installer.Installs.ShouldBe(1);
        page.HasServiceNotice.ShouldBeFalse("служба ответила — объяснять нечего");
        Text(window, "AboutXray").ShouldBe("26.10.21");
    }

    [AvaloniaFact]
    public void Missing_service_is_installed_from_the_about_page()
    {
        // Первый запуск пройден без службы — поставить ее можно отсюда, а не только с экрана ошибки.
        Installer.IsAvailable = true;
        var (window, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.None));
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>();

        page.ServiceNotice.ShouldStartWith("Служба не установлена");
        Find<Button>(window, "UpdateService").Content.ShouldBe("Установить службу");

        Press(window, "UpdateService");
        Dispatcher.UIThread.RunJobs();
        Installer.Installs.ShouldBe(1);
        Installer.Prompt.ShouldBe("Разрешите установить службу Private Gateway для работы VPN. Введите пароль администратора Mac.");
    }

    [AvaloniaFact]
    public void Older_service_shows_its_cores_says_what_happened_and_is_updated_from_this_copy()
    {
        ScriptedService? service = null;
        Installer.IsAvailable = true;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Details = new ServiceDetails("0.0.9", ContractMapping.ApiVersion, [new CoreDetails("xray", "25.8.3", true), new CoreDetails("sing-box", "1.14.3", true)]),
        });
        Installer.OnInstalled = () => service!.Details = service.Details! with { Version = AppInfo.Version, Build = AppInfo.Build };
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>();

        Text(window, "AboutXray").ShouldBe("25.8.3", "версии ядер — от службы");
        Text(window, "TunDriver").ShouldBe(OperatingSystem.IsWindows() ? "sing-box 1.14.3 · Wintun в составе sing-box" : "sing-box 1.14.3 · встроен в ОС",
            "sing-box — движок TUN; Wintun у него свой, не «не установлен» (у пользователя на Windows 2026-10-30)");
        Text(window, "AboutSecondCore").ShouldBe("sing-box 1.14.3", "и ретранслятор Hysteria2 и TUIC за Xray");
        Text(window, "ServiceState").ShouldBe("работает · 0.0.9");
        page.ServiceNotice.ShouldStartWith($"Служба 0.0.9 старше окна {AppInfo.Version}");
        Find<Button>(window, "UpdateService").IsEffectivelyVisible.ShouldBeTrue("кнопка — рядом с объяснением");
        Snapshot(window, "about-service-older");

        Press(window, "UpdateService");
        Dispatcher.UIThread.RunJobs();

        Installer.Installs.ShouldBe(1, "та же установка, что «Установить службу»: из этой копии программы");
        Installer.Prompt.ShouldBe("Разрешите обновить службу Private Gateway. Введите пароль администратора Mac.");
        page.HasServiceNotice.ShouldBeFalse("после переустановки версии совпадают");
        Text(window, "ServiceState").ShouldBe($"работает · {AppInfo.Version}");

        service!.Details = service.Details! with { Version = "0.0.8" };
        Installer.Result = ServiceInstallResult.Failed;
        page.UpdateServiceCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        page.ServiceNotice.ShouldStartWith("Службу обновить не удалось", customMessage: "неудача — словами, а не молча");

        Installer.LastError = "служба не запускается: boom";
        page.UpdateServiceCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        page.ServiceNotice.ShouldBe("Службу обновить не удалось: служба не запускается: boom", "причина — словами установки");
    }

    /// <summary>
    /// Сборка из исходников: окно и служба — обе 0.1.0, а установленная служба осталась из прежних исходников (git pull и
    /// сборка ее копию в папке службы не трогают). Окно узнает ее по коммиту и предлагает ту же переустановку.
    /// </summary>
    [AvaloniaFact]
    public void Service_of_the_same_version_from_other_sources_is_offered_the_update()
    {
        Assert.SkipWhen(AppInfo.Build.Length == 0, "окно собрано не из git — коммита в версии нет");
        ScriptedService? service = null;
        Installer.IsAvailable = true;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Details = new ServiceDetails(AppInfo.Version, ContractMapping.ApiVersion, [], "0123456789abcdef"),
        });
        Installer.OnInstalled = () => service!.Details = service.Details! with { Build = AppInfo.Build };
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>();

        page.ServiceMatch.ShouldBe(ServiceMatch.OtherBuild);
        page.ServiceNotice.ShouldStartWith($"Служба собрана из других исходников (0123456), чем окно ({AppInfo.Build[..Math.Min(7, AppInfo.Build.Length)]})");
        Find<Button>(window, "UpdateService").IsEffectivelyVisible.ShouldBeTrue("та же кнопка, что у службы прежней версии");

        Press(window, "UpdateService");
        Dispatcher.UIThread.RunJobs();

        Installer.Installs.ShouldBe(1, "переустановка из этой копии программы");
        page.HasServiceNotice.ShouldBeFalse("после переустановки служба — из тех же исходников");
    }

    /// <summary>
    /// Служба, поставленная до того, как стала называть коммит, — тоже другая сборка: у окна коммит есть, а окно и служба
    /// одной копии собираются вместе. Иначе первая же сборка с этой проверкой не заметила бы уже стоящую службу.
    /// </summary>
    [AvaloniaFact]
    public void Service_that_names_no_build_is_another_build_when_the_window_knows_its_own()
    {
        Assert.SkipWhen(AppInfo.Build.Length == 0, "окно собрано не из git — коммита в версии нет");
        Installer.IsAvailable = true;
        var (window, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Details = new ServiceDetails(AppInfo.Version, ContractMapping.ApiVersion, []),
        });
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>();

        page.ServiceMatch.ShouldBe(ServiceMatch.OtherBuild);
        page.ServiceNotice.ShouldStartWith("Служба собрана из других исходников (без коммита), чем окно");
        Find<Button>(window, "UpdateService").IsEffectivelyVisible.ShouldBeTrue();
    }

    /// <summary>
    /// Файл службы рядом с окном — из других исходников, чем окно (окно запустили <c>dotnet run</c>, а службу не
    /// пересобрали): переустановка поставила бы ту же прежнюю службу — вместо кнопки окно просит собрать программу целиком.
    /// </summary>
    [AvaloniaFact]
    public void Update_from_a_service_file_of_other_sources_is_not_offered_and_the_window_asks_to_build_everything()
    {
        Assert.SkipWhen(AppInfo.Build.Length == 0, "окно собрано не из git — коммита в версии нет");
        Installer.IsAvailable = true;
        Installer.SourceBuild = "0123456789abcdef";
        var (window, shell) = Open(gateway: sp => new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Details = new ServiceDetails(AppInfo.Version, ContractMapping.ApiVersion, [], "0123456789abcdef"),
        });
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        var page = shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>();

        page.ServiceMatch.ShouldBe(ServiceMatch.OtherBuild);
        page.ServiceNotice.ShouldStartWith("Служба рядом с окном собрана из других исходников (0123456)");
        page.ServiceNotice.ShouldContain("dotnet build PrivateGateway.slnx");
        page.CanUpdateService.ShouldBeFalse("переустановка из того же файла ничего не обновит");
        Find<Button>(window, "UpdateService").IsEffectivelyVisible.ShouldBeFalse();
    }

    [Fact]
    public void License_list_covers_every_package_the_app_ships()
    {
        // Пакеты, которые подключают сами проекты; пришедшие с ними сверяет со списком сборка выпуска по SBOM (scripts/package.cs).
        var shipped = Directory.GetFiles(Path.Combine(Repo.Root, "desktop", "src"), "*.csproj", SearchOption.AllDirectories)
            .SelectMany(p => XDocument.Load(p).Descendants("PackageReference"))
            .Where(r => (string?)r.Attribute("PrivateAssets") != "all")
            .Select(r => (string)r.Attribute("Include")!)
            .ToHashSet();

        shipped.Where(p => !AboutPageViewModel.Components.Any(c => c.Covers(p))).ShouldBeEmpty("пакет в программе есть, а его лицензии на экране нет");
        AboutPageViewModel.Components.Where(c => c.Packages.Count == 0 && c.Files.Count == 0 && c.Core is null && c.Data is null)
            .Select(c => c.Name).ShouldBeEmpty("компонент ни к чему в программе не привязан");
    }

    [Fact]
    public void License_list_covers_every_font_the_window_carries()
    {
        var src = Path.Combine(Repo.Root, "desktop", "src");
        var fonts = Directory.GetFiles(Path.Combine(src, "Client.UI", "Assets"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(src, f).Replace('\\', '/'))
            .ToList();

        fonts.ShouldNotBeEmpty();
        fonts.Where(f => !AboutPageViewModel.Components.Any(c => c.Files.Any(pattern => Matches(pattern, f))))
            .ShouldBeEmpty("шрифт в окне есть, а его лицензии на экране нет");
    }

    [Fact]
    public void Every_license_has_its_full_text_and_every_component_its_copyright()
    {
        var texts = Path.Combine(Repo.Root, "shared", "licenses", "texts");
        var used = AboutPageViewModel.Components.SelectMany(c => LicenseIds(c.License)).Distinct().ToList();

        used.Where(id => !File.Exists(Path.Combine(texts, TextName(id)))).ShouldBeEmpty("лицензия без полного текста в shared/licenses/texts");
        Directory.GetFiles(texts).Select(Path.GetFileName).Except(used.Select(TextName)).ShouldBeEmpty("текст лицензии, которой ни у кого нет");
        AboutPageViewModel.Components.Where(c => string.IsNullOrWhiteSpace(c.Copyright) || !c.Url.StartsWith("https://", StringComparison.Ordinal))
            .Select(c => c.Name).ShouldBeEmpty("у компонента нет строки авторства или ссылки — THIRD-PARTY-NOTICES без них неполный");
    }

    [Fact]
    public void License_list_covers_every_core_the_service_runs()
    {
        // Ядро или геобаза — то, у чего в shared/cores закреплена версия: xray.version, sing-box.version, geosite.version.
        var cores = Directory.GetFiles(Path.Combine(Repo.Root, "shared", "cores"), "*.version").Select(f => Path.GetFileNameWithoutExtension(f)).ToList();

        cores.ShouldNotBeEmpty();
        cores.Where(core => !AboutPageViewModel.Components.Any(c => c.Core == core || c.Data == core + ".dat"))
            .ShouldBeEmpty("ядро или геобаза в службе есть, а лицензии на экране нет");
        AboutPageViewModel.Components.Single(c => c.Data == "geosite.dat").License.ShouldBe("MIT", "своя сборка из v2fly/domain-list-community");
        AboutPageViewModel.Components.Single(c => c.Core == "sing-box").License.ShouldBe("GPL-3.0-or-later");
    }

    // Выражение SPDX → идентификаторы: «MIT OR Apache-2.0» → MIT, Apache-2.0.
    private static IEnumerable<string> LicenseIds(string expression) =>
        expression.Replace("(", " ", StringComparison.Ordinal).Replace(")", " ", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t is not ("OR" or "AND" or "WITH"));

    // Текст GPL один на «-only» и «-or-later»: разница — в строке разрешения, а не в тексте.
    private static string TextName(string id) => id.Replace("-only", string.Empty, StringComparison.Ordinal).Replace("-or-later", string.Empty, StringComparison.Ordinal) + ".txt";

    private static bool Matches(string pattern, string path) =>
        pattern.EndsWith('*') ? path.StartsWith(pattern[..^1], StringComparison.Ordinal) : path == pattern;

    /// <summary>
    /// «О программе» с установленной службой, которая на вопрос об обновлении отвечает <paramref name="offer"/>;
    /// <paramref name="account"/> — с сохраненным входом в аккаунт (лента обновлений — от <see cref="WindowHarness.AccountApi"/>).
    /// </summary>
    private (MainWindow Window, AboutPageViewModel Page, ScriptedService Service) OpenAboutWith(UpdateOffer? offer, bool account = false)
    {
        ScriptedService? service = null;
        var (window, shell) = Open(gateway: sp => service = new ScriptedService(Time, () => sp.GetRequiredService<SettingsService>().Current, ServiceKind.Installed)
        {
            Update = offer,
        }, account: account, signedIn: account);
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        return (window, shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>(), service!);
    }

    private (MainWindow Window, ShellViewModel Shell, AboutPageViewModel Page) OpenAbout()
    {
        var (window, shell) = Open();
        shell.NavigateCommand.Execute(Pages.About);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, shell.CurrentPage.ShouldBeOfType<AboutPageViewModel>());
    }
}
