using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using PrivateGateway.Client.Application.Import;
using PrivateGateway.Client.Application.Servers;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.UI.Services;
using PrivateGateway.Client.UI.ViewModels;
using PrivateGateway.Client.UI.Views;

namespace PrivateGateway.Client.Tests.UI;

/// <summary>
/// «Добавить профиль» (доска 3) на эталонах shared/testdata; снимок — для сверки с
/// docs/design/screens/03-import.png.
/// </summary>
public sealed class ImportPageTests : WindowHarness
{
    private static readonly string Subscription =
        File.ReadAllText(Path.Combine(Repo.Root, "shared", "testdata", "subscriptions", "base64", "mixed.txt"));

    [AvaloniaFact]
    public async Task Clipboard_marks_do_not_change_the_address_or_its_query()
    {
        var (_, _, page) = OpenImport();
        const string url = "https://sub.example.com/sub/fake%2Btoken?key=a+b%2Fc#tag";
        ImportParser.TrimLinkEdges($" \uFEFF\u200B{url}\u200B \n").ShouldBe(url);
        Downloads.Pending = new TaskCompletionSource<string>();
        Clipboard.Text = $"\u200B{url}\uFEFF";
        var pending = page.FromClipboardCommand.ExecuteAsync(null);
        page.IsBusy.ShouldBeTrue();
        Downloads.Pending.SetResult(Subscription);
        await pending;
        page.HasPreview.ShouldBeTrue();
    }

    [AvaloniaFact]
    public async Task Editing_a_checked_link_invalidates_the_servers_that_would_be_added()
    {
        var (_, _, page) = OpenImport();
        page.OpenLinkCommand.Execute(null);
        page.LinkText = "trojan://pw-a@192.0.2.1:443#A";
        await page.CheckLinkCommand.ExecuteAsync(null);
        page.CanAdd.ShouldBeTrue();

        page.LinkText = "trojan://pw-b@192.0.2.2:443#B";

        page.HasPreview.ShouldBeFalse();
        page.CanAdd.ShouldBeFalse("добавлять можно только проверенный текущий ввод");
        await page.CheckLinkCommand.ExecuteAsync(null);
        page.Preview.ShouldNotBeNull().Servers.ShouldHaveSingleItem().Name.ShouldBe("B");
    }

    [AvaloniaFact]
    public async Task Opening_the_link_card_drops_a_pending_subscription_and_its_name()
    {
        var (_, _, page) = OpenImport();
        Downloads.Pending = new TaskCompletionSource<string>();
        Clipboard.Text = "https://sub.example.com/slow";
        var pending = page.FromClipboardCommand.ExecuteAsync(null);
        page.IsBusy.ShouldBeTrue();

        page.OpenLinkCommand.Execute(null);
        Downloads.Pending.SetResult(Subscription);
        await pending;

        page.IsLink.ShouldBeTrue();
        page.HasPreview.ShouldBeFalse();
        page.ProfileName.ShouldBeEmpty();
        page.IsBusy.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task A_new_link_can_be_checked_before_the_old_download_finishes()
    {
        var (_, _, page) = OpenImport();
        Downloads.Pending = new TaskCompletionSource<string>();
        page.OpenLinkCommand.Execute(null);
        page.LinkText = "https://sub.example.com/slow";
        var pending = page.CheckLinkCommand.ExecuteAsync(null);

        page.LinkText = "trojan://pw-new@192.0.2.2:443#New";
        page.CheckLinkCommand.CanExecute(null).ShouldBeTrue();
        await page.CheckLinkCommand.ExecuteAsync(null);
        Downloads.Pending.SetResult(Subscription);
        await pending;

        page.Preview.ShouldNotBeNull().Servers.ShouldHaveSingleItem().Name.ShouldBe("New");
        page.ProfileName.ShouldBeEmpty();
    }

    [AvaloniaFact]
    public async Task Opening_the_link_card_drops_a_qr_result_still_being_decoded()
    {
        var (_, _, page) = OpenImport();
        var pending = page.FromImageAsync(QrPicture("trojan://pw-old@192.0.2.1:443#Old"));

        page.OpenLinkCommand.Execute(null);
        await pending;

        page.IsLink.ShouldBeTrue();
        page.HasPreview.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Duplicate_json_keys_are_shown_as_an_import_error()
    {
        var (_, _, page) = OpenImport();
        Clipboard.Text = "{\"outbounds\":[],\"outbounds\":[]}";

        await page.FromClipboardCommand.ExecuteAsync(null);

        page.HasPreview.ShouldBeTrue();
        page.FailedText.ShouldBe("1");
        page.CanAdd.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Clipboard_subscription_shows_preview_and_adds_new_servers()
    {
        var (window, shell, page) = OpenImport();
        shell.IsIslandVisible.ShouldBeFalse("экран-шаг без островка");
        Clipboard.Text = Subscription;

        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Find<Border>(window, "Sheet").IsVisible.ShouldBeFalse();
        Text(window, "FormatText").ShouldBe("base64 · VLESS / Hy2 / Trojan", "порядок — как в фильтре списка серверов");
        Text(window, "FoundCount").ShouldBe("4");
        Text(window, "NewCount").ShouldBe("3");
        Text(window, "DuplicatesCount").ShouldBe("0");
        Text(window, "FailedCount").ShouldBe("1");
        page.FailedLabel.ShouldBe("ошибка");
        page.ErrorLines.ShouldBe(["Строка 4: неверный порт — пропущено."]);
        Find<Button>(window, "AddButton").Content.ShouldBe("Добавить 3 сервера");
        page.ProfileName = "Основной список";
        Snapshot(window, "import");

        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        shell.Toast.Text.ShouldBe("Добавлено 3 сервера");
        shell.CurrentKey.ShouldBe(Pages.Servers);
        var servers = shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>();
        var group = servers.Groups.ShouldHaveSingleItem();
        group.Title.ShouldBe("Основной список · 3");
        group.Rows.Select(r => r.Name).ShouldBe(["Нидерланды 01", "Trojan", "Hy2"], ignoreOrder: true);
        shell.Protection.HasServer.ShouldBeTrue("первый добавленный выбран");
        Secrets.Values.Keys.Count(k => k.StartsWith("server:", StringComparison.Ordinal)).ShouldBe(3);
    }

    [AvaloniaFact]
    public async Task Clash_config_from_clipboard_lists_servers_and_skipped_lines()
    {
        var (window, _, page) = OpenImport();
        Clipboard.Text = File.ReadAllText(Path.Combine(Repo.Root, "shared", "testdata", "subscriptions", "clash", "mixed.txt"));

        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Text(window, "FormatText").ShouldStartWith("Clash · VLESS / ");
        Text(window, "FoundCount").ShouldBe("18");
        Text(window, "NewCount").ShouldBe("8");
        Text(window, "FailedCount").ShouldBe("10");
        page.ErrorLines[0].ShouldBe("Строка 53: протокол не поддерживается — пропущено.");
        Find<Button>(window, "AddButton").Content.ShouldBe("Добавить 8 серверов");
    }

    [AvaloniaFact]
    public async Task Qr_code_from_a_screen_snapshot_in_the_clipboard_is_imported()
    {
        var (window, _, page) = OpenImport();
        var link = File.ReadAllText(Path.Combine(Repo.Root, "shared", "testdata", "links", "vless", "private-gateway.txt")).Trim();
        Clipboard.Image = QrPicture(link);

        Press(window, "FromQr");
        await WaitForPreviewAsync(page);

        page.IsQr.ShouldBeTrue();
        OpenFiles.ImagePickerOpened.ShouldBe(0, "картинка есть в буфере — окно «Открыть» не нужно");
        Text(window, "FoundCount").ShouldBe("1");
        Text(window, "FormatText").ShouldBe("ссылки · VLESS");
        Find<Button>(window, "AddButton").Content.ShouldBe("Добавить 1 сервер");
    }

    [AvaloniaFact]
    public async Task Without_a_snapshot_the_qr_card_opens_a_picture()
    {
        var (window, _, page) = OpenImport();
        OpenFiles.Image = ("qr.png", QrPicture("trojan://pw-qr@198.51.100.9:443#С картинки"));

        Press(window, "FromQr");
        await WaitForPreviewAsync(page);

        OpenFiles.ImagePickerOpened.ShouldBe(1);
        page.Preview.ShouldNotBeNull().Servers.ShouldHaveSingleItem().Name.ShouldBe("С картинки");
    }

    [AvaloniaFact]
    public async Task Picture_without_a_code_says_so()
    {
        var (window, _, page) = OpenImport();
        Clipboard.Image = new ImagePixels(200, 100, Enumerable.Repeat((byte)0xFF, 200 * 100 * 4).ToArray());

        await page.FromQrCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.HasPreview.ShouldBeFalse();
        Text(window, "Message").ShouldBe("QR-код не найден: снимите область с кодом крупнее или выберите другую картинку");
    }

    [AvaloniaFact]
    public async Task Code_read_after_leaving_the_screen_is_dropped()
    {
        var (_, _, page) = OpenImport();

        var reading = page.FromImageAsync(QrPicture("trojan://pw-late@198.51.100.9:443#Поздно"));
        page.BackCommand.Execute(null);
        await reading;
        Dispatcher.UIThread.RunJobs();

        page.HasPreview.ShouldBeFalse("пока распознавали, пользователь ушел — предпросмотр не нужен");
    }

    [AvaloniaFact]
    public void Qr_card_tells_how_to_take_a_snapshot_on_this_os()
    {
        var (_, _, page) = OpenImport();

        page.QrText.ShouldBe(OperatingSystem.IsWindows() ? "Снимок области (Win+Shift+S) или картинка с кодом"
            : OperatingSystem.IsMacOS() ? "Снимок области (Shift+Ctrl+Cmd+4) или картинка с кодом"
            : "Снимок области в буфер обмена или картинка с кодом");
    }

    /// <summary>Распознавание идет в фоне: ждать предпросмотра, прокручивая очередь интерфейса.</summary>
    private static async Task WaitForPreviewAsync(ImportPageViewModel page)
    {
        for (var i = 0; i < 200 && !page.HasPreview && !page.HasMessage; i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }

        page.Message.ShouldBeNull();
    }

    /// <summary>QR-код как снимок: по 4 пикселя на модуль, белое поле в 4 модуля.</summary>
    private static ImagePixels QrPicture(string text)
    {
        var modules = QrCode.Encode(text);
        var size = (modules.GetLength(0) + 8) * 4;
        var pixels = Enumerable.Repeat((byte)0xFF, size * size * 4).ToArray();
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (my, mx) = ((y / 4) - 4, (x / 4) - 4);
                if (my >= 0 && mx >= 0 && my < modules.GetLength(0) && mx < modules.GetLength(1) && modules[my, mx])
                {
                    var at = ((y * size) + x) * 4;
                    pixels[at] = pixels[at + 1] = pixels[at + 2] = 0;
                }
            }
        }

        return new ImagePixels(size, size, pixels);
    }

    [AvaloniaFact]
    public async Task Second_import_of_the_same_text_finds_only_duplicates()
    {
        var (_, _, page) = OpenImport();
        Clipboard.Text = Subscription;
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.AddCommand.Execute(null);

        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.NewText.ShouldBe("0");
        page.DuplicatesText.ShouldBe("3");
        page.AddText.ShouldBe("Новых серверов нет");
        page.CanAdd.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Same_server_with_a_pinned_certificate_updates_the_saved_one_from_the_import_page()
    {
        const string pin = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var (_, shell, page) = OpenImport();
        Clipboard.Text = "trojan://pw-pin@198.51.100.31:443?sni=example.com&allowInsecure=1#Self-signed";
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.AddCommand.Execute(null);

        // Тот же сервер с «pcs»: новых нет, но у сохраненного обновится защита (решение 484) — кнопка не гаснет.
        Clipboard.Text = $"trojan://pw-pin@198.51.100.31:443?sni=example.com&pcs={pin}#Self-signed";
        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.NewText.ShouldBe("0");
        page.DuplicatesText.ShouldBe("1");
        page.AddText.ShouldBe("Обновить защиту 1 сервера");
        page.CanAdd.ShouldBeTrue();

        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        shell.Toast.Text.ShouldBe("Защита обновлена у 1 сервера");
        var store = Service<IServerStore>();
        store.Definition(store.Servers.ShouldHaveSingleItem().Id)!.Security.PinnedPeerCertSha256.ShouldBe([pin]);
    }

    [AvaloniaFact]
    public async Task Preview_counts_again_when_the_saved_servers_change()
    {
        const string pin = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var (_, _, page) = OpenImport();
        Clipboard.Text = "trojan://pw-re@198.51.100.32:443?sni=example.com&allowInsecure=1#Self-signed";
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.AddCommand.Execute(null);
        Clipboard.Text = $"trojan://pw-re@198.51.100.32:443?sni=example.com&pcs={pin}#Self-signed";
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.AddText.ShouldBe("Обновить защиту 1 сервера");

        // Сервер удалили, пока предпросмотр открыт: кнопка говорит то, что сделает импорт, — добавит его.
        var store = Service<IServerStore>();
        store.Remove(store.Servers.Single().Id);
        Dispatcher.UIThread.RunJobs();

        page.NewText.ShouldBe("1");
        page.AddText.ShouldBe("Добавить 1 сервер");
    }

    [AvaloniaFact]
    public async Task Tcp_vision_and_xhttp_from_one_address_remain_two_profiles_in_one_subscription()
    {
        var (window, shell, page) = OpenImport();
        var url = new Uri("https://sub.example.com/sub/fake-two-transports");
        const string key = "AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE";
        const string alternateKey = "AgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI";
        const string account = "vless://11111111-2222-3333-4444-555555555555@198.51.100.20:";
        Downloads.Responses[url] =
            $"{account}8444?encryption=none&type=xhttp&security=reality&sni=example.com&fp=chrome&pbk={alternateKey}&sid=02&path=%2Fabcdefghijklmnop&mode=auto#Gateway%20XHTTP\n"
            + $"{account}8443?encryption=none&type=tcp&security=reality&sni=example.com&fp=chrome&pbk={key}&sid=01&flow=xtls-rprx-vision#Gateway%20TCP%20Vision";

        page.OpenLinkCommand.Execute(null);
        page.LinkText = url.ToString();
        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.HasSubscriptionVariants.ShouldBeTrue();
        page.NewText.ShouldBe("2");
        Find<TextBlock>(window, "SubscriptionVariantsHint").IsVisible.ShouldBeTrue();
        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        var store = Service<IServerStore>();
        store.Subscriptions.ShouldHaveSingleItem().CanUpdate.ShouldBeTrue();
        var definitions = store.Servers.Select(s => store.Definition(s.Id)!).ToList();
        definitions.Count.ShouldBe(2);
        var tcp = definitions.Single(d => d.Transport.Kind == TransportKind.Tcp);
        var xhttp = definitions.Single(d => d.Transport.Kind == TransportKind.Xhttp);
        tcp.Options.Flow.ShouldBe("xtls-rprx-vision");
        tcp.Security.RealityPublicKey.ShouldBe(key, "у TCP свой ключ, профиль XHTTP не должен его перезаписать");
        tcp.Security.RealityShortId.ShouldBe("01");
        xhttp.Options.Flow.ShouldBeNull();
        xhttp.Security.RealityPublicKey.ShouldBe(alternateKey);
        xhttp.Security.RealityShortId.ShouldBe("02");
        definitions.Select(d => d.Credentials.Uuid).Distinct().ShouldHaveSingleItem();
        shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>().Groups.ShouldHaveSingleItem().Rows.Count.ShouldBe(2);
    }

    [AvaloniaFact]
    public async Task Subscription_address_is_downloaded_named_by_host_and_kept_as_a_secret()
    {
        var (window, shell, page) = OpenImport();
        var url = new Uri("https://sub.example.com/api/v1/client/subscribe?token=fake-token-1");
        Downloads.Responses[url] = Subscription;

        page.OpenLinkCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Find<TextBox>(window, "LinkText").Text = "  " + url + "  ";
        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Downloads.Requested.ShouldBe([url]);
        page.ProfileName.ShouldBe("sub.example.com");
        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        var servers = shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>();
        servers.Groups.ShouldHaveSingleItem().Title.ShouldBe("sub.example.com · 3");
        Secrets.Values.ShouldContain(kv => kv.Key.StartsWith("subscription:", StringComparison.Ordinal) && kv.Value == url.ToString());
    }

    [AvaloniaFact]
    public async Task The_same_subscription_added_again_updates_its_group_and_says_so()
    {
        // У пользователя 2026-11-01: повторно добавленная подписка давала вторую группу с тем же названием (решение 528).
        var (window, shell, page) = OpenImport();
        var url = new Uri("https://sub.example.com/api/v1/client/subscribe?token=fake-token-1");
        var links = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(Subscription.Trim()))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Downloads.Responses[url] = string.Join('\n', links.Take(2));
        page.OpenLinkCommand.Execute(null);
        page.LinkText = url.ToString();
        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        page.HasExistingSubscription.ShouldBeFalse();
        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        shell.NavigateCommand.Execute(Pages.Add);
        Dispatcher.UIThread.RunJobs();
        page = shell.CurrentPage.ShouldBeOfType<ImportPageViewModel>();
        Downloads.Responses[url] = Subscription;
        page.OpenLinkCommand.Execute(null);
        page.LinkText = url.ToString();
        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.ExistingSubscriptionText.ShouldBe("Этот список серверов уже добавлен — «sub.example.com». Серверы обновятся в нем: новые добавятся, пропавшие из списка удалятся.");
        Find<TextBlock>(window, "ExistingSubscription").IsEffectivelyVisible.ShouldBeTrue();
        Find<TextBox>(window, "ProfileName").IsEffectivelyVisible.ShouldBeFalse("название уже есть — менять его здесь незачем");

        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        shell.Toast.Text.ShouldBe("«sub.example.com» обновлена: новых 1, удалено 0");
        var servers = shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>();
        servers.Groups.ShouldHaveSingleItem().Title.ShouldBe("sub.example.com · 3", "одна группа, а не две");
    }

    [AvaloniaFact]
    public async Task Known_subscription_can_refresh_a_short_id_without_new_servers_but_not_from_a_broken_list()
    {
        var (window, shell, page) = OpenImport();
        var url = new Uri("https://sub.example.com/sub/feed");
        var folder = Path.Combine(Repo.Root, "shared", "testdata", "links");
        var link = File.ReadAllText(Path.Combine(folder, "vless", "reality-vision.txt")).Trim();
        var other = File.ReadAllText(Path.Combine(folder, "trojan", "ws.txt")).Trim();
        Downloads.Responses[url] = link + "\n" + other;
        Clipboard.Text = url.ToString();
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var store = Service<IServerStore>();
        var id = store.Servers.Single(s => s.Protocol == ProxyProtocol.Vless).Id;
        shell.NavigateCommand.Execute(Pages.Add);
        Dispatcher.UIThread.RunJobs();
        page = shell.CurrentPage.ShouldBeOfType<ImportPageViewModel>();

        var changed = link.Replace("sid=0123abcd", "sid=6789abcd", StringComparison.Ordinal);
        Downloads.Responses[url] = changed + "\nnot-a-link";
        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        page.CanAdd.ShouldBeFalse();
        Find<Button>(window, "AddButton").IsEffectivelyEnabled.ShouldBeFalse();
        page.ExistingSubscriptionText.ShouldNotBeNull().ShouldContain("Предыдущий список сохранен");
        store.Servers.Count.ShouldBe(2);
        store.Definition(id)!.Security.RealityShortId.ShouldBe("0123abcd");

        Downloads.Responses[url] = changed;
        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        page.NewText.ShouldBe("0");
        page.Preview.ShouldNotBeNull().Renewals.ShouldBe(0);
        page.AddText.ShouldBe("Обновить");
        Find<Button>(window, "AddButton").IsEffectivelyEnabled.ShouldBeTrue();
        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        store.Servers.ShouldHaveSingleItem().Id.ShouldBe(id);
        store.Definition(id)!.Security.RealityShortId.ShouldBe("6789abcd");
    }

    [AvaloniaFact]
    public async Task Profile_title_of_the_subscription_becomes_the_suggested_name()
    {
        var (window, _, page) = OpenImport();
        var url = new Uri("https://panel.example.com/sub/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        Downloads.Responses[url] = File.ReadAllText(Path.Combine(Repo.Root, "shared", "testdata", "subscriptions", "private-gateway", "base64.txt"));
        Downloads.Titles[url] = "Ноутбук";

        page.OpenLinkCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Find<TextBox>(window, "LinkText").Text = url.ToString();
        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.ProfileName.ShouldBe("Ноутбук", "имя устройства из Profile-Title, а не домен панели");
        Text(window, "FormatText").ShouldBe("base64 · VLESS");
    }

    [AvaloniaFact]
    public async Task Failed_download_is_explained_without_the_address()
    {
        var (window, _, page) = OpenImport();
        page.OpenLinkCommand.Execute(null);
        page.LinkText = "https://sub.example.com/secret-path";

        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        page.HasPreview.ShouldBeFalse();
        Text(window, "Message").ShouldBe("Список серверов не загрузился: сервер ответил 404 — такого списка серверов нет, проверьте ссылку");
        Text(window, "Message")!.ShouldNotContain("secret-path");
    }

    [AvaloniaFact]
    public async Task Pasted_links_without_a_name_go_to_my_servers()
    {
        var (_, shell, page) = OpenImport();
        page.OpenLinkCommand.Execute(null);
        page.LinkText = File.ReadAllText(Path.Combine(Repo.Root, "shared", "testdata", "links", "trojan", "ws.txt"));

        await page.CheckLinkCommand.ExecuteAsync(null);
        page.ProfileName.ShouldBeEmpty();
        page.AddCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        shell.Toast.Text.ShouldBe("Добавлен 1 сервер");
        shell.CurrentPage.ShouldBeOfType<ServersPageViewModel>().Groups.ShouldHaveSingleItem().Title.ShouldBe("Мои серверы · 1");
    }

    [AvaloniaFact]
    public async Task File_name_becomes_the_profile_name()
    {
        var (_, _, page) = OpenImport();
        OpenFiles.File = ("Работа.txt", Subscription);

        await page.FromFileCommand.ExecuteAsync(null);

        page.ProfileName.ShouldBe("Работа");
        page.NewText.ShouldBe("3");
        page.IsFile.ShouldBeTrue();
    }

    [AvaloniaFact]
    public async Task Empty_clipboard_and_text_without_links_are_explained()
    {
        var (window, _, page) = OpenImport();

        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Text(window, "Message").ShouldBe("В буфере обмена нет текста со ссылками");

        Clipboard.Text = "просто текст";
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.Message.ShouldBeNull();
        page.HasPreview.ShouldBeTrue("строка без ссылки — ошибка разбора, видна в предпросмотре");
        page.ErrorLines.ShouldBe(["Строка 1: не похоже на ссылку — пропущено."]);
        page.CanAdd.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Without_an_os_secret_store_nothing_can_be_added()
    {
        Secrets.Available = false;
        var (window, _, page) = OpenImport();
        Clipboard.Text = Subscription;

        await page.FromClipboardCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Text(window, "StoreWarning").ShouldStartWith("Хранилище для тестов недоступно: серверы с ключами сохранить нельзя.");
        page.CanAdd.ShouldBeFalse();
        Find<Button>(window, "AddButton").IsEffectivelyEnabled.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Subscription_over_plain_http_is_marked_as_insecure()
    {
        var (window, _, page) = OpenImport();
        var url = new Uri("http://sub.example.com/sub/fake-token-2");
        Downloads.Responses[url] = Subscription;
        page.OpenLinkCommand.Execute(null);
        page.LinkText = url.ToString();

        await page.CheckLinkCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Find<TextBlock>(window, "InsecureWarning").IsEffectivelyVisible.ShouldBeTrue();
        page.CanAdd.ShouldBeTrue("предупреждение, а не запрет: у многих панелей подписка только по http");

        Clipboard.Text = Subscription;
        await page.FromClipboardCommand.ExecuteAsync(null);
        page.IsInsecure.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Late_subscription_answer_does_not_replace_a_newer_source()
    {
        var (_, _, page) = OpenImport();
        Downloads.Pending = new TaskCompletionSource<string>();
        page.OpenLinkCommand.Execute(null);
        page.LinkText = "https://sub.example.com/slow";
        var download = page.CheckLinkCommand.ExecuteAsync(null);
        page.IsBusy.ShouldBeTrue();
        page.CanAdd.ShouldBeFalse();

        Clipboard.Text = File.ReadAllText(Path.Combine(Repo.Root, "shared", "testdata", "links", "trojan", "ws.txt"));
        await page.FromClipboardCommand.ExecuteAsync(null);
        Downloads.Pending.SetResult(Subscription);
        await download;

        page.IsBusy.ShouldBeFalse();
        page.FoundText.ShouldBe("1", "остался разбор буфера обмена");
        page.ProfileName.ShouldBeEmpty("имя подписки не подставилось");
        page.CanAdd.ShouldBeTrue();
    }

    [AvaloniaFact]
    public async Task Answer_that_comes_after_leaving_the_page_is_dropped()
    {
        var (_, shell, page) = OpenImport();
        Downloads.Pending = new TaskCompletionSource<string>();
        page.OpenLinkCommand.Execute(null);
        page.LinkText = "https://sub.example.com/slow";
        var download = page.CheckLinkCommand.ExecuteAsync(null);

        page.BackCommand.Execute(null);
        Downloads.Pending.SetResult(Subscription);
        await download;

        shell.CurrentKey.ShouldBe(Pages.Home);
        page.HasPreview.ShouldBeFalse();
        page.IsBusy.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task Many_errors_are_listed_first_three_then_counted()
    {
        var (_, _, page) = OpenImport();
        Clipboard.Text = string.Join('\n', "a", "b", "c", "d", "e");

        await page.FromClipboardCommand.ExecuteAsync(null);

        page.FailedText.ShouldBe("5");
        page.FailedLabel.ShouldBe("ошибок");
        page.ErrorLines.ShouldBe([
            "Строка 1: не похоже на ссылку — пропущено.",
            "Строка 2: не похоже на ссылку — пропущено.",
            "Строка 3: не похоже на ссылку — пропущено.",
            "И еще строк с ошибками: 2.",
        ]);
    }

    [AvaloniaFact]
    public async Task Back_returns_to_the_page_it_came_from_and_forgets_the_preview()
    {
        var (_, shell) = Open();
        shell.NavigateCommand.Execute(Pages.Servers);
        shell.NavigateCommand.Execute(Pages.Add);
        var page = shell.CurrentPage.ShouldBeOfType<ImportPageViewModel>();
        Clipboard.Text = Subscription;
        await page.FromClipboardCommand.ExecuteAsync(null);

        page.BackCommand.Execute(null);

        shell.CurrentKey.ShouldBe(Pages.Servers);
        shell.IsIslandVisible.ShouldBeTrue();
        page.HasPreview.ShouldBeFalse();
        page.IsClipboard.ShouldBeFalse();
    }

    private (MainWindow Window, ShellViewModel Shell, ImportPageViewModel Page) OpenImport()
    {
        var (window, shell) = Open();
        shell.NavigateCommand.Execute(Pages.Add);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, shell.CurrentPage.ShouldBeOfType<ImportPageViewModel>());
    }
}
