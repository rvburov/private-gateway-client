using System.Text.Json.Nodes;
using PrivateGateway.Client.Application.Import;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Account;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Network.Xray;

namespace PrivateGateway.Client.Tests.Unit;

/// <summary>Конфиг Xray-core из эталонных ссылок shared/testdata и настроек.</summary>
public sealed class XrayConfigTests
{
    /// <summary>Пароль связи с TUN — заведомо ненастоящий.</summary>
    private const string TunKey = "tun-password-1";

    private static readonly string Links = Path.Combine(FindRoot(), "shared", "testdata", "links");

    [Fact]
    public void Vless_reality_vision_becomes_a_vless_outbound_with_reality()
    {
        var config = Build(Link("vless/reality-vision"));

        var proxy = Outbound(config, XrayConfigBuilder.ProxyTag);
        proxy["protocol"]!.GetValue<string>().ShouldBe("vless");
        var server = proxy["settings"]!["vnext"]![0]!;
        (server["address"]!.GetValue<string>(), server["port"]!.GetValue<int>()).ShouldBe(("203.0.113.24", 443));
        var user = server["users"]![0]!;
        (user["id"]!.GetValue<string>(), user["encryption"]!.GetValue<string>(), user["flow"]!.GetValue<string>())
            .ShouldBe(("11111111-2222-3333-4444-555555555555", "none", "xtls-rprx-vision"));
        var stream = proxy["streamSettings"]!;
        (stream["network"]!.GetValue<string>(), stream["security"]!.GetValue<string>()).ShouldBe(("raw", "reality"));
        var reality = stream["realitySettings"]!;
        reality["serverName"]!.GetValue<string>().ShouldBe("www.example.com");
        reality["fingerprint"]!.GetValue<string>().ShouldBe("chrome");
        reality["publicKey"]!.GetValue<string>().ShouldBe("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        reality["shortId"]!.GetValue<string>().ShouldBe("0123abcd");

        var link = Link("vless/reality-vision");
        var noFingerprint = link with { Security = link.Security with { Fingerprint = null } };
        Outbound(Build(noFingerprint), XrayConfigBuilder.ProxyTag)["streamSettings"]!["realitySettings"]!["fingerprint"]!.GetValue<string>()
            .ShouldBe("chrome", "REALITY без отпечатка не работает");
    }

    [Fact]
    public void Only_the_chosen_server_is_an_exit_without_balancer_or_fallback()
    {
        var config = Build(Link("vless/reality-vision"), connection: ConnectionSettings.Default with { TlsFragment = true, Mux = true });

        // Наружу через сервер — только выбранный; остальные выходы — напрямую (freedom) или блок.
        var outbounds = config["outbounds"]!.AsArray().Select(o => o!.AsObject()).ToList();
        outbounds.Where(o => o["protocol"]!.GetValue<string>() is not ("freedom" or "blackhole"))
            .ShouldHaveSingleItem()["tag"]!.GetValue<string>().ShouldBe(XrayConfigBuilder.ProxyTag);
        outbounds.Single(o => o["tag"]!.GetValue<string>() == XrayConfigBuilder.ProxyTag)["settings"]!["vnext"]!.AsArray()
            .ShouldHaveSingleItem()!["address"]!.GetValue<string>().ShouldBe("203.0.113.24");
        config.ContainsKey("observatory").ShouldBeFalse("без проверок, по которым ядро само выбрало бы другой выход");
        config.ContainsKey("burstObservatory").ShouldBeFalse();
        config["routing"]!.AsObject().ContainsKey("balancers").ShouldBeFalse();
        config["routing"]!["rules"]!.AsArray().ShouldAllBe(r => r!.AsObject().ContainsKey("outboundTag") && !r.AsObject().ContainsKey("balancerTag"));
    }

    [Fact]
    public void Probe_config_pairs_each_local_inbound_with_its_own_server()
    {
        var probe = XrayConfigBuilder.BuildProbe(
            [Link("vless/reality-vision"), Link("hysteria2/hy2-short-scheme"), Link("trojan/ws")],
            [20001, 20002, 20003],
            ConnectionSettings.Default with { TlsFragment = true });

        probe.Rejections.ShouldBe([null, CoreRejection.UnsupportedProtocol, null]);
        var config = probe.Config.ShouldNotBeNull();
        var inbounds = config["inbounds"]!.AsArray();
        inbounds.Select(i => (i!["port"]!.GetValue<int>(), i["listen"]!.GetValue<string>(), i["protocol"]!.GetValue<string>()))
            .ShouldBe([(20001, "127.0.0.1", "socks"), (20003, "127.0.0.1", "socks")]);
        var rules = config["routing"]!["rules"]!.AsArray()
            .Select(r => (r!["inboundTag"]![0]!.GetValue<string>(), r["outboundTag"]!.GetValue<string>())).ToList();
        rules.ShouldBe([("probe-in-0", "probe-out-0"), ("probe-in-2", "probe-out-2")]);
        Outbound(config, "probe-out-0")["settings"]!["vnext"]![0]!["address"]!.GetValue<string>().ShouldBe("203.0.113.24");
        Outbound(config, "probe-out-2")["protocol"]!.GetValue<string>().ShouldBe("trojan");
        Outbound(config, "probe-out-2")["streamSettings"]!["sockopt"]!["dialerProxy"]!.GetValue<string>().ShouldBe(XrayConfigBuilder.FragmentTag);
        Outbound(config, XrayConfigBuilder.FragmentTag)["protocol"]!.GetValue<string>().ShouldBe("freedom");
        config["log"]!["access"]!.GetValue<string>().ShouldBe("none");

        XrayConfigBuilder.BuildProbe([Link("tuic/bbr")], [20001], ConnectionSettings.Default).Config.ShouldBeNull();

        // Hysteria2 с ретранслятором проверяется: его вход ведет в выход к ретранслятору.
        var relayed = XrayConfigBuilder.BuildProbe([Link("vless/reality-vision"), Link("hysteria2/hy2-short-scheme")], [20001, 20002],
            ConnectionSettings.Default, [null, new RelayLink(31500, "relay-user", "relay-pass")]);
        relayed.Rejections.ShouldBe([null, null]);
        Outbound(relayed.Config.ShouldNotBeNull(), "probe-out-1")["settings"]!["servers"]![0]!["port"]!.GetValue<int>().ShouldBe(31500);

        // С именем и паролем замера — у каждого входа: другая программа на машине через них к серверам не пройдет.
        var locked = XrayConfigBuilder.BuildProbe([Link("vless/reality-vision"), Link("trojan/ws")], [20001, 20002], ConnectionSettings.Default,
            account: new SocksAccount("probe-user", "probe-pass")).Config.ShouldNotBeNull();
        foreach (var inbound in locked["inbounds"]!.AsArray())
        {
            inbound!["settings"]!["auth"]!.GetValue<string>().ShouldBe("password");
            var account = inbound["settings"]!["accounts"]!.AsArray().ShouldHaveSingleItem()!;
            (account["user"]!.GetValue<string>(), account["pass"]!.GetValue<string>()).ShouldBe(("probe-user", "probe-pass"));
        }
    }

    [Fact]
    public void Tls_transports_carry_path_host_alpn_and_service_name()
    {
        var xhttp = Outbound(Build(Link("vless/tls-xhttp")), XrayConfigBuilder.ProxyTag)["streamSettings"]!;
        xhttp["network"]!.GetValue<string>().ShouldBe("xhttp");
        (xhttp["xhttpSettings"]!["path"]!.GetValue<string>(), xhttp["xhttpSettings"]!["host"]!.GetValue<string>()).ShouldBe(("/xh", "cdn.example.org"));
        xhttp["tlsSettings"]!["serverName"]!.GetValue<string>().ShouldBe("example.org");
        xhttp["tlsSettings"]!["alpn"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["h2", "http/1.1"]);
        xhttp["xhttpSettings"]!["mode"].ShouldBeNull("режим не задан — выбирает ядро");
        Outbound(Build(Link("vless/reality-xhttp-mode")), XrayConfigBuilder.ProxyTag)["streamSettings"]!["xhttpSettings"]!["mode"]!.GetValue<string>()
            .ShouldBe("stream-one", "режим XHTTP из ссылки — в конфиг ядра");

        var grpc = Outbound(Build(Link("vless/grpc-raw-utf8-name")), XrayConfigBuilder.ProxyTag)["streamSettings"]!;
        (grpc["network"]!.GetValue<string>(), grpc["grpcSettings"]!["serviceName"]!.GetValue<string>()).ShouldBe(("grpc", "grpc-svc"));

        var trojan = Outbound(Build(Link("trojan/ws")), XrayConfigBuilder.ProxyTag);
        trojan["protocol"]!.GetValue<string>().ShouldBe("trojan");
        trojan["settings"]!["servers"]![0]!["password"]!.GetValue<string>().ShouldBe("pw-trojan-1");
        trojan["streamSettings"]!["wsSettings"]!["path"]!.GetValue<string>().ShouldBe("/tr");
    }

    [Fact]
    public void Pinned_certificate_goes_to_the_core_and_allow_insecure_does_not()
    {
        var pinned = Outbound(Build(Link("vless/tls-pinned-cert")), XrayConfigBuilder.ProxyTag)["streamSettings"]!["tlsSettings"]!;
        pinned["pinnedPeerCertSha256"]!.GetValue<string>().ShouldBe("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90,0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0");
        pinned["verifyPeerCertByName"]!.GetValue<string>().ShouldBe("example.com,example.org");

        var trojan = Link("trojan/ws");
        var insecure = Outbound(Build(trojan with { Security = trojan.Security with { AllowInsecure = true } }), XrayConfigBuilder.ProxyTag);
        var tls = insecure["streamSettings"]!["tlsSettings"]!.AsObject();
        tls.ContainsKey("allowInsecure").ShouldBeFalse("Xray-core 26.x конфиг с allowInsecure не запускает (решение 480)");
        tls.ContainsKey("pinnedPeerCertSha256").ShouldBeFalse();
        tls.ContainsKey("verifyPeerCertByName").ShouldBeFalse();
    }

    [Fact]
    public void Vmess_shadowsocks_and_wireguard_have_their_own_settings()
    {
        var vmess = Outbound(Build(Link("vmess/ws-tls")), XrayConfigBuilder.ProxyTag);
        vmess["protocol"]!.GetValue<string>().ShouldBe("vmess");
        vmess["settings"]!["vnext"]![0]!["users"]![0]!["security"]!.GetValue<string>().ShouldBe("auto");
        vmess["streamSettings"]!["tlsSettings"]!["fingerprint"]!.GetValue<string>().ShouldBe("firefox");

        var ss = Outbound(Build(Link("shadowsocks/2022-plain-userinfo")), XrayConfigBuilder.ProxyTag);
        var ssServer = ss["settings"]!["servers"]![0]!;
        (ssServer["method"]!.GetValue<string>(), ssServer["password"]!.GetValue<string>()).ShouldBe(("2022-blake3-aes-128-gcm", "aaaaaaaaaaaaaaaaaaaaaa=="));
        ss["streamSettings"]!["security"]!.GetValue<string>().ShouldBe("none");

        var wg = Outbound(Build(Link("wireguard/basic")), XrayConfigBuilder.ProxyTag);
        wg["protocol"]!.GetValue<string>().ShouldBe("wireguard");
        wg["streamSettings"].ShouldBeNull();
        var settings = wg["settings"]!;
        settings["secretKey"]!.GetValue<string>().ShouldBe("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa=");
        settings["peers"]![0]!["endpoint"]!.GetValue<string>().ShouldBe("192.0.2.33:51820");
        settings["address"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["10.0.0.2/32", "fd00::2/128"]);
        settings["mtu"]!.GetValue<int>().ShouldBe(1420);
        settings["noKernelTun"]!.GetValue<bool>().ShouldBeTrue("свой стек Xray, а не адаптер wgN ОС: служба от root его бы подняла, а блок его не пропускает");
    }

    [Fact]
    public void Hysteria2_and_tuic_go_to_the_sing_box_relay_and_without_it_are_refused()
    {
        XrayConfigBuilder.Build(Request(Link("hysteria2/hy2-short-scheme"))).ShouldBe(new XrayConfigResult(null, CoreRejection.UnsupportedProtocol));
        XrayConfigBuilder.Build(Request(Link("tuic/bbr"))).Rejection.ShouldBe(CoreRejection.UnsupportedProtocol);
        (XrayConfigBuilder.NeedsRelay(Link("hysteria2/obfs-insecure")), XrayConfigBuilder.NeedsRelay(Link("tuic/bbr")),
            XrayConfigBuilder.NeedsRelay(Link("vless/reality-vision"))).ShouldBe((true, true, false));

        // С ретранслятором: выход сервера — SOCKS5 с паролем к нему на 127.0.0.1, без адреса сервера (его знает ретранслятор), а
        // ключи сервера в конфиг Xray не попадают.
        var relay = new RelayLink(31500, "relay-user", "relay-pass");
        var config = XrayConfigBuilder.Build(Request(Link("hysteria2/obfs-insecure")), new TunLink(31000, TunKey, "203.0.113.57"), relay: relay)
            .Config.ShouldNotBeNull();
        var proxy = Outbound(config, XrayConfigBuilder.ProxyTag);
        proxy["protocol"]!.GetValue<string>().ShouldBe("socks");
        var server = proxy["settings"]!["servers"]!.AsArray().ShouldHaveSingleItem()!;
        (server["address"]!.GetValue<string>(), server["port"]!.GetValue<int>()).ShouldBe(("127.0.0.1", 31500));
        var user = server["users"]!.AsArray().ShouldHaveSingleItem()!;
        (user["user"]!.GetValue<string>(), user["pass"]!.GetValue<string>()).ShouldBe(("relay-user", "relay-pass"));
        proxy["streamSettings"].ShouldBeNull();
        config.ToJsonString().ShouldNotContain("pw-hy2-1");
        config.ToJsonString().ShouldNotContain("pw-obfs-1");
        XrayConfigBuilder.Build(Request(Link("tuic/bbr") with { Credentials = new ServerCredentials(Uuid: "11111111-2222-3333-4444-555555555555") }),
            relay: relay).Rejection.ShouldBe(CoreRejection.MissingCredentials, "TUIC без пароля");
        XrayConfigBuilder.Build(Request(Link("tuic/bbr") with { Credentials = new ServerCredentials(Password: "pw-tuic-1") }), relay: relay).Rejection
            .ShouldBe(CoreRejection.MissingCredentials, "TUIC без UUID");
        var noKey = Link("vless/reality-vision") with { Credentials = new ServerCredentials() };
        XrayConfigBuilder.Build(Request(noKey)).Rejection.ShouldBe(CoreRejection.MissingCredentials);
        var quic = Link("vless/reality-vision") with { Transport = TransportOptions.Quic };
        XrayConfigBuilder.Build(Request(quic)).Rejection.ShouldBe(CoreRejection.UnsupportedTransport);
    }

    [Fact]
    public void Inbound_is_local_unless_the_proxy_is_opened_to_the_lan()
    {
        var vpn = Build(Link("vless/reality-vision"), mode: ConnectionMode.Vpn, connection: ConnectionSettings.Default with { ProxyAllowLan = true });
        var inbound = vpn["inbounds"]![0]!;
        (inbound["protocol"]!.GetValue<string>(), inbound["port"]!.GetValue<int>(), inbound["listen"]!.GetValue<string>())
            .ShouldBe(("socks", 10808, "127.0.0.1"), "в режиме VPN вход только для своего TUN");
        inbound["sniffing"]!["routeOnly"]!.GetValue<bool>().ShouldBeTrue();

        var lan = Build(Link("vless/reality-vision"), mode: ConnectionMode.Proxy, connection: ConnectionSettings.Default with { ProxyAllowLan = true, ProxyPort = 2080 });
        (lan["inbounds"]![0]!["listen"]!.GetValue<string>(), lan["inbounds"]![0]!["port"]!.GetValue<int>()).ShouldBe(("0.0.0.0", 2080));

        var local = Build(Link("vless/reality-vision"), mode: ConnectionMode.Proxy);
        local["inbounds"]![0]!["listen"]!.GetValue<string>().ShouldBe("127.0.0.1");
    }

    [Fact]
    public void Log_never_records_sites()
    {
        var config = Build(Link("vless/reality-vision"), connection: ConnectionSettings.Default with { CoreLog = CoreLogLevel.Debug });

        config["log"]!["access"]!.GetValue<string>().ShouldBe("none");
        config["log"]!["dnsLog"]!.GetValue<bool>().ShouldBeFalse();
        config["log"]!["loglevel"]!.GetValue<string>().ShouldBe("debug");
        Build(Link("vless/reality-vision"))["log"]!["loglevel"]!.GetValue<string>().ShouldBe("warning");
    }

    [Fact]
    public void Legacy_profile_dns_still_matches_the_desktop_default_label()
    {
        // Старое сохраненное значение не меняется из-за нового имени пункта: оно по-прежнему выбирает Cloudflare.
        var legacy = System.Text.Json.JsonSerializer.Deserialize<ProtectionSettings>("{\"Dns\":0}").ShouldNotBeNull();
        legacy.Dns.ShouldBe(DnsChoice.Profile);
        Servers(Build(Link("vless/reality-vision"), protection: legacy)).ShouldBe(["https://1.1.1.1/dns-query"]);

        foreach (var language in new[] { "ru", "en" })
        {
            var texts = JsonNode.Parse(File.ReadAllText(Path.Combine(FindRoot(), "shared", "specifications", "localization", language + ".json")))!;
            texts["prot.dns.default"]!.GetValue<string>().Contains("Cloudflare", StringComparison.Ordinal).ShouldBeTrue(
                "подпись DNS по умолчанию должна соответствовать настоящему конфигу, а не только имени Profile");
        }
    }

    [Fact]
    public void Dns_follows_protection_settings()
    {
        Servers(Build(Link("vless/reality-vision"))).ShouldBe([XrayConfigBuilder.DefaultDns]);
        Servers(Build(Link("vless/reality-vision"), protection: ProtectionSettings.Default with { Dns = DnsChoice.Quad9Doh }))
            .ShouldBe(["https://9.9.9.9/dns-query"]);
        var custom = Build(Link("vless/reality-vision"), protection: ProtectionSettings.Default with
        {
            Dns = DnsChoice.Custom,
            CustomDns = "192.0.2.53",
            Addresses = AddressPreference.Ipv4Only,
        });
        Servers(custom).ShouldBe(["192.0.2.53"]);
        custom["dns"]!["queryStrategy"]!.GetValue<string>().ShouldBe("UseIPv4");
        DirectStrategy(custom).ShouldBe("ForceIPv4", "при ошибке DNS ядра ОС не должна подменить выбор IPv4 или резолвера");
    }

    [Theory]
    [InlineData(true, AddressPreference.PreferIpv4, "UseIP", false)]
    [InlineData(false, AddressPreference.PreferIpv4, "UseIP", false)]
    [InlineData(true, AddressPreference.PreferIpv6, "UseIP", false)]
    [InlineData(true, AddressPreference.Ipv4Only, "UseIPv4", true)]
    [InlineData(false, AddressPreference.Ipv4Only, "UseIPv4", true)]
    public void Ipv4_only_asks_dns_for_ipv4_only_and_blocks_ipv6_of_programs(bool blockIpv6, AddressPreference addresses, string strategy, bool closed)
    {
        var config = Build(Link("vless/reality-vision"), protection: ProtectionSettings.Default with { BlockIpv6 = blockIpv6, Addresses = addresses });

        // С AAAA в ответе правило «IPv6 — в блок» по адресам имени (IPIfNonMatch) закрыло бы и сайт, доступный по IPv4.
        config["dns"]!["queryStrategy"]!.GetValue<string>().ShouldBe(strategy);
        var ipv6 = config["routing"]!["rules"]!.AsArray().SingleOrDefault(r => r!["ip"] is JsonArray ip && ip[0]!.GetValue<string>() == "::/0");
        if (!closed)
        {
            ipv6.ShouldBeNull("IPv6 идет через сервер; без IPv6 у сервера его закрывает TUN, а не правило по адресам имени");
            return;
        }

        ipv6.ShouldNotBeNull()["outboundTag"]!.GetValue<string>().ShouldBe(XrayConfigBuilder.BlockTag);
        ipv6["inboundTag"]!.AsArray().Select(t => t!.GetValue<string>()).ShouldBe([XrayConfigBuilder.InboundTag],
            "только программы: собственный DNS ядра, заданный адресом IPv6, идет через сервер");
    }

    [Fact]
    public void Lan_rule_lists_its_networks_and_the_core_needs_no_geoip_database()
    {
        var config = Build(Link("vless/reality-vision"), routing: new RoutingSettings(RoutingMode.AllTraffic, [], [new DomainRule("geosite:category-ads-all", RuleAction.Block)]));

        var lan = config["routing"]!["rules"]!.AsArray().Single(r => r!["ip"]?[0]?.GetValue<string>() == XrayConfigBuilder.LocalNetworks[0])!;
        lan["ip"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(XrayConfigBuilder.LocalNetworks);
        config.ToJsonString().ShouldNotContain("geoip:", customMessage: "geoip.dat в выпуск не идет: без него ядро не запустилось бы с таким правилом");
        MustBeLocal.Except(XrayConfigBuilder.LocalNetworks).ShouldBeEmpty("частные, CGNAT, петля, link-local, групповые и адреса документации IPv4 — локальные");
        XrayConfigBuilder.LocalNetworks.ShouldNotContain("2001:db8::/32", "адреса документации IPv6 — не локальные, как в геобазе закрепленной версии");
    }

    [Fact]
    public void Rules_block_the_lan_and_ipv6_and_keep_direct_only_in_split_mode()
    {
        var rules = new[]
        {
            new DomainRule("example.com", RuleAction.Direct),
            new DomainRule("*.example.net", RuleAction.Block),
            new DomainRule("geosite:category-ads-all", RuleAction.Block),
            new DomainRule("example.org", RuleAction.Proxy),
            new DomainRule("198.51.100.0/24", RuleAction.Direct),
            new DomainRule("203.0.113.9", RuleAction.Block),
        };

        var all = Rules(Build(Link("vless/reality-vision"), routing: new RoutingSettings(RoutingMode.AllTraffic, [], rules)));
        all.ShouldBe(
        [
            (Local, "block"),
            ("domain:domain:example.net", "block"), ("domain:domain:example.org", "proxy"), ("domain:geosite:category-ads-all", "block"),
            ("ip:203.0.113.9", "block"),
        ], "адрес и подсеть — условием IP; точнее — раньше: домены, списки, адреса (решение 739)");

        var split = Rules(Build(Link("vless/reality-vision"),
            protection: ProtectionSettings.Default with { AllowLan = true, BlockIpv6 = false },
            routing: new RoutingSettings(RoutingMode.Split, [], rules)));
        split[0].ShouldBe((Local, "direct"), "локальная сеть разрешена");
        split.ShouldContain(("domain:domain:example.com", "direct"));
        split.ShouldContain(("ip:198.51.100.0/24", "direct"));
        split.ShouldNotContain(("ip:::/0", "block"));
        Rules(Build(Link("vless/reality-vision"), protection: ProtectionSettings.Default with { Addresses = AddressPreference.Ipv4Only }))
            .ShouldContain(("ip:::/0", "block"), "«Только IPv4» — IPv6 закрыт и в правилах");
    }

    [Theory]
    [InlineData("192.168.1.53", true)]
    [InlineData("fd00::53", true)]
    [InlineData("9.9.9.9", false)]
    [InlineData("https://192.168.1.53/dns-query", false)]
    public void Own_dns_in_a_private_network_is_asked_directly_even_with_the_lan_closed(string custom, bool direct)
    {
        var config = Build(Link("vless/reality-vision"), protection: ProtectionSettings.Default with { Dns = DnsChoice.Custom, CustomDns = custom });

        var rules = Rules(config);
        if (direct)
        {
            rules.IndexOf(("ip:" + custom, "direct")).ShouldBe(rules.IndexOf((Local, "block")) - 1, "раньше закрытия локальной сети");
            config["routing"]!["rules"]!.AsArray().Single(r => r!["ip"]?[0]?.GetValue<string>() == custom)!["port"]!.GetValue<string>().ShouldBe("53");
        }
        else
        {
            rules.ShouldNotContain(r => r.Outbound == "direct");
        }
    }

    [Fact]
    public void Mux_and_tls_fragment_are_added_when_chosen_but_mux_not_with_vision()
    {
        var connection = ConnectionSettings.Default with { Mux = true, TlsFragment = true, Fingerprint = TlsFingerprint.Safari };

        var vision = Build(Link("vless/reality-vision"), connection: connection);
        Outbound(vision, XrayConfigBuilder.ProxyTag)["mux"].ShouldBeNull("Mux несовместим с XTLS Vision");
        Outbound(vision, XrayConfigBuilder.ProxyTag)["streamSettings"]!["sockopt"]!["dialerProxy"]!.GetValue<string>().ShouldBe(XrayConfigBuilder.FragmentTag);
        Outbound(vision, XrayConfigBuilder.FragmentTag)["settings"]!["fragment"]!["packets"]!.GetValue<string>().ShouldBe("tlshello");
        Outbound(vision, XrayConfigBuilder.ProxyTag)["streamSettings"]!["realitySettings"]!["fingerprint"]!.GetValue<string>().ShouldBe("safari");

        var trojan = Build(Link("trojan/ws"), connection: connection);
        Outbound(trojan, XrayConfigBuilder.ProxyTag)["mux"]!["enabled"]!.GetValue<bool>().ShouldBeTrue();
        Build(Link("trojan/ws"))["outbounds"]!.AsArray().Select(o => o!["tag"]!.GetValue<string>()).ShouldBe(["proxy", "direct", "block"]);
    }

    [Theory]
    [InlineData("example.com", false, "domain:example.com")]
    [InlineData("example.com", true, "full:example.com")]
    [InlineData("*.example.com", true, "domain:example.com")]
    [InlineData("*.local", false, "domain:local")]
    [InlineData("geosite:category-ads-all", true, "geosite:category-ads-all")]
    public void Site_patterns_become_xray_conditions(string pattern, bool exact, string condition)
    {
        XrayConfigBuilder.DomainCondition(pattern, exact).ShouldBe(condition);
    }

    /// <summary>Решение 739: точнее — раньше, иначе правило для части сайта терялось за правилом для всего сайта.</summary>
    [Fact]
    public void More_precise_rules_are_checked_first_whatever_the_list_order()
    {
        var rules = new[]
        {
            new DomainRule("youtube.com", RuleAction.Block),
            new DomainRule("geosite:google", RuleAction.Proxy),
            new DomainRule("198.51.100.0/24", RuleAction.Block),
            new DomainRule("music.youtube.com", RuleAction.Proxy),
            new DomainRule("example.com", RuleAction.Block, Exact: true),
            new DomainRule("198.51.100.7", RuleAction.Proxy),
            new DomainRule("*.example.com", RuleAction.Proxy),
        };

        Rules(Build(Link("vless/reality-vision"), routing: new RoutingSettings(RoutingMode.AllTraffic, [], rules))).Skip(1).ShouldBe(
        [
            ("domain:full:example.com", "block"),
            ("domain:domain:music.youtube.com", "proxy"),
            ("domain:domain:youtube.com", "block"),
            ("domain:domain:example.com", "proxy"),
            ("domain:geosite:google", "proxy"),
            ("ip:198.51.100.7", "proxy"),
            ("ip:198.51.100.0/24", "block"),
        ]);
        new DomainRule("*.example.com", RuleAction.Block, Exact: true).IsExact.ShouldBeFalse("у зоны «только этот адрес» не действует");
        new DomainRule("203.0.113.9", RuleAction.Block, Exact: true).IsExact.ShouldBeFalse();
    }

    /// <summary>
    /// Решение 740: «Остальные сайты: Блокировать» — разрешенные сайты, затем «Пропускается всегда» через VPN, остальное с
    /// входов программ — в блок. «Напрямую» в режиме «Весь трафик» — разрешение через VPN, в раздельном — напрямую.
    /// </summary>
    [Fact]
    public void Block_others_lets_through_allowed_sites_and_system_services_and_blocks_the_rest()
    {
        var rules = new[]
        {
            new DomainRule("youtube.com", RuleAction.Proxy),
            new DomainRule("example.com", RuleAction.Direct),
            new DomainRule("ads.youtube.com", RuleAction.Block),
        };

        var config = Build(Link("vless/reality-vision"), routing: new RoutingSettings(RoutingMode.AllTraffic, [], rules, BlockOthers: true));
        Rules(config).ShouldBe(
        [
            (Local, "block"),
            ("domain:domain:ads.youtube.com", "block"),
            ("domain:domain:youtube.com", "proxy"),
            ("domain:domain:example.com", "proxy"),
            ("domain:domain:" + AlwaysAllowed.Domains[0], "proxy"),
            ("port:123", "proxy"),
            ("inbound:" + XrayConfigBuilder.InboundTag, "block"),
        ]);
        var json = config["routing"]!["rules"]!.AsArray();
        json[^3]!["domain"]!.AsArray().Select(d => d!.GetValue<string>()).ShouldBe(
            [.. AlwaysAllowed.Domains.Append(AccountSite.Address.Host).Select(d => "domain:" + d)], "и сайт Private Gateway: вход и обновления");
        json[^2]!["network"]!.GetValue<string>().ShouldBe("udp", "точное время (NTP)");
        json[^1]!["network"]!.GetValue<string>().ShouldBe("tcp,udp");

        var split = Rules(Build(Link("vless/reality-vision"), routing: new RoutingSettings(RoutingMode.Split, [], rules, BlockOthers: true)));
        split.ShouldContain(("domain:domain:example.com", "direct"));
        split[^1].ShouldBe(("inbound:" + XrayConfigBuilder.InboundTag, "block"));
        Rules(Build(Link("vless/reality-vision"), routing: new RoutingSettings(RoutingMode.AllTraffic, [], rules)))
            .ShouldNotContain(r => r.Condition.StartsWith("inbound:", StringComparison.Ordinal), "по умолчанию остальное открывается");
    }

    /// <summary>«Пропускается всегда» одно на все платформы: shared/specifications/routing/always-allowed.json.</summary>
    [Fact]
    public void Always_allowed_matches_the_shared_list()
    {
        using var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRoot(), "shared", "specifications", "routing", "always-allowed.json")));
        var groups = file.RootElement.GetProperty("domains");
        string[] Group(string name) => [.. groups.GetProperty(name).EnumerateArray().Select(e => e.GetString()!)];

        AlwaysAllowed.Updates.ShouldBe(Group("updates"));
        AlwaysAllowed.Time.ShouldBe(Group("time"));
        AlwaysAllowed.Network.ShouldBe(Group("network"));
        AlwaysAllowed.Notifications.ShouldBe(Group("notifications"));
        AlwaysAllowed.Certificates.ShouldBe(Group("certificates"));
        groups.EnumerateObject().Select(g => g.Name).ShouldBe(["updates", "time", "network", "notifications", "certificates"]);
        AlwaysAllowed.UdpPorts.ShouldBe([.. file.RootElement.GetProperty("udpPorts").EnumerateArray().Select(e => e.GetInt32())]);
        AlwaysAllowed.Domains.ShouldAllBe(d => SitePattern.IsPlainDomain(d));
    }

    [Fact]
    public void Probe_inbound_goes_straight_to_the_server_past_every_rule()
    {
        var probe = new ProbeLink(32000, "probe-user", "probe-pass");
        var routing = new RoutingSettings(RoutingMode.Split, [], [new DomainRule("cp.cloudflare.com", RuleAction.Direct)]);
        var request = Request(Link("vless/reality-vision")) with { Routing = routing, Protection = ProtectionSettings.Default with { AllowLan = true } };

        foreach (var config in new[]
        {
            XrayConfigBuilder.Build(request, probe: probe).Config!,
            XrayConfigBuilder.Build(request, new TunLink(31000, TunKey, "198.51.100.20"), probe).Config!,
        })
        {
            var inbound = config["inbounds"]!.AsArray().Single(i => i!["tag"]!.GetValue<string>() == XrayConfigBuilder.ProbeTag)!;
            (inbound["listen"]!.GetValue<string>(), inbound["port"]!.GetValue<int>(), inbound["settings"]!["auth"]!.GetValue<string>())
                .ShouldBe(("127.0.0.1", 32000, "password"), "вход проверки — только для службы");
            var first = config["routing"]!["rules"]![0]!;
            (first["inboundTag"]![0]!.GetValue<string>(), first["outboundTag"]!.GetValue<string>())
                .ShouldBe((XrayConfigBuilder.ProbeTag, XrayConfigBuilder.ProxyTag),
                    "первым правилом и прямо в сервер: ни «Напрямую» для проверочного адреса, ни локальная сеть пробу не обманут");
        }

        XrayConfigBuilder.Build(request).Config!["inbounds"]!.AsArray().ShouldHaveSingleItem("без пробы — один вход");
    }

    [Fact]
    public void Counters_for_the_total_speed_are_read_only_and_on_loopback()
    {
        var request = Request(Link("vless/reality-vision"));
        var counted = new ProbeLink(32000, "probe-user", "probe-pass", StatsPort: 32001);

        foreach (var config in new[]
        {
            XrayConfigBuilder.Build(request, probe: counted).Config!,
            XrayConfigBuilder.Build(request with { Connection = request.Connection with { VpnSystemProxy = true } },
                new TunLink(31000, TunKey, "198.51.100.20"), counted).Config!,
        })
        {
            config["stats"].ShouldBeOfType<JsonObject>();
            var api = config["api"]!;
            api["listen"]!.GetValue<string>().ShouldBe("127.0.0.1:32001", "счетчики — только для службы на этой машине");
            api["services"]!.AsArray().Select(s => s!.GetValue<string>()).ShouldBe(["StatsService"], "только чтение счетчиков: ядром не управлять");
            var system = config["policy"]!["system"]!;
            (system["statsInboundUplink"]!.GetValue<bool>(), system["statsInboundDownlink"]!.GetValue<bool>()).ShouldBe((true, true));
            config["inbounds"]!.AsArray().Select(i => i!["tag"]!.GetValue<string>()).ShouldNotContain("api", "API — не вход для программ");
        }

        XrayConfigBuilder.CountedInbounds.ShouldBe([XrayConfigBuilder.InboundTag, XrayConfigBuilder.LocalProxyTag]);
        foreach (var plain in new[] { XrayConfigBuilder.Build(request).Config!, XrayConfigBuilder.Build(request, probe: counted with { StatsPort = 0 }).Config! })
        {
            plain["api"].ShouldBeNull("без порта счетчиков API нет");
            plain["stats"].ShouldBeNull();
            plain["policy"].ShouldBeNull();
        }
    }

    [Fact]
    public void Tun_link_takes_only_its_own_tun_and_dials_the_resolved_address()
    {
        var tun = new TunLink(31000, TunKey, "198.51.100.20");
        var server = Link("vless/reality-vision");

        var config = XrayConfigBuilder.Build(Request(server), tun).Config.ShouldNotBeNull();

        var inbound = config["inbounds"]!.AsArray().ShouldHaveSingleItem()!;
        (inbound["listen"]!.GetValue<string>(), inbound["port"]!.GetValue<int>(), inbound["protocol"]!.GetValue<string>())
            .ShouldBe(("127.0.0.1", 31000, "shadowsocks"), "вход только для своего TUN: на 127.0.0.1 и с паролем на подключение");
        (inbound["settings"]!["method"]!.GetValue<string>(), inbound["settings"]!["password"]!.GetValue<string>(), inbound["settings"]!["network"]!.GetValue<string>())
            .ShouldBe((TunLink.Method, TunKey, "tcp,udp"), "UDP — датаграммами на тот же порт, без UDP ASSOCIATE (решение 481)");
        Outbound(config, XrayConfigBuilder.DirectTag)["settings"]!["finalRules"]![0]!["action"]!.GetValue<string>()
            .ShouldBe("allow", "Xray-core 26.x у входа Shadowsocks закрывает частные адреса — куда можно, решают правила конфига");
        var proxy = Outbound(config, XrayConfigBuilder.ProxyTag);
        proxy["settings"]!["vnext"]![0]!["address"]!.GetValue<string>().ShouldBe("198.51.100.20");
        proxy["streamSettings"]!["realitySettings"]!["serverName"]!.GetValue<string>()
            .ShouldBe(server.Security.Sni, "имя для TLS — прежнее, меняется только адрес соединения");
        Outbound(config, XrayConfigBuilder.DnsTag)["protocol"]!.GetValue<string>().ShouldBe("dns");
        var dns = config["routing"]!["rules"]![0]!;
        (dns["port"]!.GetValue<string>(), dns["outboundTag"]!.GetValue<string>(), dns["inboundTag"]![0]!.GetValue<string>())
            .ShouldBe(("53", XrayConfigBuilder.DnsTag, XrayConfigBuilder.InboundTag),
                "DNS из TUN — первым правилом, раньше блока локальной сети: запрос к роутеру тоже отвечает Xray");
        Build(server)["outbounds"]!.AsArray().ShouldNotContain(o => o!["tag"]!.GetValue<string>() == XrayConfigBuilder.DnsTag, "в режиме прокси DNS спрашивают программы сами");

        var trojan = Outbound(XrayConfigBuilder.Build(Request(Link("trojan/ws")), tun).Config!, XrayConfigBuilder.ProxyTag);
        trojan["settings"]!["servers"]![0]!["address"]!.GetValue<string>().ShouldBe("198.51.100.20");

        var wireguard = Outbound(XrayConfigBuilder.Build(Request(Link("wireguard/preshared-key")), tun with { ServerAddress = "2001:db8::20" }).Config!,
            XrayConfigBuilder.ProxyTag);
        wireguard["settings"]!["peers"]![0]!["endpoint"]!.GetValue<string>().ShouldEndWith("]:" + Link("wireguard/preshared-key").Port);
        wireguard["settings"]!["peers"]![0]!["endpoint"]!.GetValue<string>().ShouldStartWith("[2001:db8::20]");
        Outbound(XrayConfigBuilder.Build(Request(Link("wireguard/preshared-key")), tun).Config!, XrayConfigBuilder.ProxyTag)["settings"]!["peers"]![0]!["endpoint"]!
            .GetValue<string>().ShouldBe("198.51.100.20:" + Link("wireguard/preshared-key").Port);
    }

    [Fact]
    public void Fake_dns_answers_tun_queries_from_its_pool_and_restores_names()
    {
        var tun = new TunLink(31000, TunKey, "198.51.100.20");
        var server = Link("vless/reality-vision");
        var fake = ProtectionSettings.Default with { FakeDns = true };

        var config = XrayConfigBuilder.Build(Request(server, protection: fake), tun).Config.ShouldNotBeNull();

        var dnsRules = Outbound(config, XrayConfigBuilder.DnsTag)["settings"]!["rules"]!.AsArray();
        (dnsRules[0]!["action"]!.GetValue<string>(), dnsRules[0]!["qType"]!.GetValue<string>()).ShouldBe(("hijack", "1,28"), "A и AAAA отвечает DNS конфига");
        (dnsRules[1]!["action"]!.GetValue<string>(), dnsRules[1]!["rCode"]!.GetValue<int>())
            .ShouldBe(("return", 5), "PTR, SRV, MX, TXT — сразу отказ REFUSED, а не тайм-аут DNS ОС на каждый");
        dnsRules.Count.ShouldBe(2);
        var pool = config["fakedns"]!.AsArray().ShouldHaveSingleItem()!;
        (pool["ipPool"]!.GetValue<string>(), pool["poolSize"]!.GetValue<int>()).ShouldBe(("198.18.0.0/15", 65535));
        Servers(config).ShouldBe([NcsiNames(server), "fakedns", XrayConfigBuilder.DefaultDns],
            "запросы из TUN — сначала FakeDNS, кроме имен проверки сети Windows и самого сервера; свои запросы Xray FakeDNS пропускают");
        Servers(XrayConfigBuilder.Build(Request(server with { Host = "vpn.example.com" }, protection: fake), tun).Config!)[0]
            .ShouldBe($"{XrayConfigBuilder.DefaultDns} → domain:msftncsi.com,domain:msftconnecttest.com,full:vpn.example.com",
                "сервер по имени: служба ищет его адрес и через DNS ОС в туннеле — ей нужен настоящий");
        Sniffing(config).ShouldBe((true, "http,tls,quic,fakedns", false, true),
            "имя по адресу из пула; для остальных адресов домен — только для правил");
        DirectStrategy(config).ShouldBe("ForceIPv4v6", "имя из FakeDNS разрешает только DNS ядра с предпочтением IPv4");
        DirectStrategy(XrayConfigBuilder.Build(Request(server, protection: fake with { Addresses = AddressPreference.PreferIpv6 }), tun).Config!)
            .ShouldBe("ForceIPv6v4", "по «Приоритету адресов»");

        var bare = XrayConfigBuilder.Build(Request(server, protection: fake, connection: ConnectionSettings.Default with { Sniffing = false }), tun).Config!;
        Sniffing(bare).ShouldBe((true, "fakedns", true, true), "без распознавания FakeDNS берет имя по адресу, не читая данных");

        var proxy = Build(server, ConnectionMode.Proxy, fake);
        proxy.ContainsKey("fakedns").ShouldBeFalse("в режиме прокси программы отдают имя сами");
        Servers(proxy).ShouldBe([XrayConfigBuilder.DefaultDns]);
        Sniffing(proxy).ShouldBe((true, "http,tls,quic", false, true));
        DirectStrategy(proxy).ShouldBe("AsIs");

        Strategy(config).ShouldBe("AsIs", "правилам адрес имени не нужен — имя разрешает сервер, без запроса к DNS через туннель");
        Strategy(XrayConfigBuilder.Build(Request(server, protection: fake with { AllowLan = true }), tun).Config!)
            .ShouldBe("IPIfNonMatch", "локальная сеть разрешена — имя с адресом в ней идет напрямую");
        var subnet = new RoutingSettings(RoutingMode.Split, [], [new DomainRule("203.0.113.0/24", RuleAction.Direct)]);
        Strategy(XrayConfigBuilder.Build(Request(server, protection: fake, routing: subnet), tun).Config!)
            .ShouldBe("IPIfNonMatch", "правило для подсети сравнивает и адреса имен");
        var names = new RoutingSettings(RoutingMode.Split, [], [new DomainRule("example.com", RuleAction.Direct)]);
        Strategy(XrayConfigBuilder.Build(Request(server, protection: fake, routing: names), tun).Config!).ShouldBe("AsIs");
        Strategy(proxy).ShouldBe("IPIfNonMatch");

        var plain = XrayConfigBuilder.Build(Request(server), tun).Config!;
        Strategy(plain).ShouldBe("IPIfNonMatch");
        plain.ContainsKey("fakedns").ShouldBeFalse();
        Servers(plain).ShouldBe([XrayConfigBuilder.DefaultDns]);
        Sniffing(plain).ShouldBe((true, "http,tls,quic", false, true));
    }

    [Theory]
    [InlineData(DnsChoice.Profile, null, XrayConfigBuilder.DefaultDns)]
    [InlineData(DnsChoice.Quad9Doh, null, "https://9.9.9.9/dns-query")]
    [InlineData(DnsChoice.Custom, "https://dns.example.com/dns-query", "https://dns.example.com/dns-query")]
    [InlineData(DnsChoice.Custom, "192.168.1.53", "192.168.1.53")]
    public void Real_names_never_fall_back_to_a_fake_address_or_a_second_resolver(DnsChoice choice, string? custom, string expected)
    {
        var server = Link("vless/reality-vision") with { Host = "vpn.example.com" };
        var tun = new TunLink(31000, TunKey, "198.51.100.20");
        var protection = ProtectionSettings.Default with { FakeDns = true, Dns = choice, CustomDns = custom };
        var config = XrayConfigBuilder.Build(Request(server, protection: protection), tun).Config.ShouldNotBeNull();
        var dns = config["dns"]!;
        dns["disableFallbackIfMatch"]!.GetValue<bool>().ShouldBeTrue("ошибка служебного имени не должна вести к FakeDNS");
        Servers(config).ShouldBe([$"{expected} → domain:msftncsi.com,domain:msftconnecttest.com,full:vpn.example.com", "fakedns", expected]);
        dns["servers"]![0]!["timeoutMs"].ShouldBeNull("полный штатный срок резолвера");
        dns["enableParallelQuery"].ShouldBeNull("успех FakeDNS не должен отправлять дополнительный запрос");
        var plain = XrayConfigBuilder.Build(Request(server, protection: protection with { FakeDns = false }), tun).Config.ShouldNotBeNull();
        Servers(plain).ShouldBe([expected]);
        plain["dns"]!["disableFallbackIfMatch"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Direct_site_rules_cover_programs_but_never_the_cores_own_resolver(bool vpn, bool extraProxy)
    {
        var routing = new RoutingSettings(RoutingMode.Split, [], [
            new DomainRule("1.1.1.0/24", RuleAction.Direct),
            new DomainRule("dns.example.com", RuleAction.Direct),
            new DomainRule("blocked.example.com", RuleAction.Block),
        ], BlockOthers: true);
        var request = Request(Link("vless/reality-vision"), vpn ? ConnectionMode.Vpn : ConnectionMode.Proxy,
            connection: ConnectionSettings.Default with { VpnSystemProxy = extraProxy }, routing: routing);
        var config = XrayConfigBuilder.Build(request, vpn ? new TunLink(31000, TunKey, "198.51.100.20") : null).Config.ShouldNotBeNull();
        var rules = config["routing"]!["rules"]!.AsArray();
        var direct = rules.Where(r => r!["outboundTag"]!.GetValue<string>() == XrayConfigBuilder.DirectTag).ToList();
        direct.Count.ShouldBe(2);
        foreach (var rule in direct)
        {
            rule!["inboundTag"]!.AsArray().Select(tag => tag!.GetValue<string>()).ShouldBe(
                extraProxy ? new[] { XrayConfigBuilder.InboundTag, XrayConfigBuilder.LocalProxyTag } : new[] { XrayConfigBuilder.InboundTag });
        }

        rules.Single(r => r!["domain"]?[0]?.GetValue<string>() == "domain:blocked.example.com")!["inboundTag"]
            .ShouldBeNull("явное правило блокировки действует и на запросы ядра");
        config["outbounds"]![0]!["tag"]!.GetValue<string>().ShouldBe(XrayConfigBuilder.ProxyTag, "выход ядра по умолчанию");
        Servers(config).ShouldBe([XrayConfigBuilder.DefaultDns]);
    }

    [Fact]
    public void Fake_dns_with_split_programs_gets_a_bypass_inbound_straight_to_direct()
    {
        var server = Link("vless/reality-vision");
        var fake = ProtectionSettings.Default with { FakeDns = true };
        var split = new RoutingSettings(RoutingMode.Split, [new BypassApp("/opt/game/game", "Игра")], []);
        var request = Request(server, protection: fake, routing: split);

        XrayConfigBuilder.NeedsBypassInbound(request).ShouldBeTrue();
        XrayConfigBuilder.NeedsBypassInbound(request with { Protection = ProtectionSettings.Default }).ShouldBeFalse("без FakeDNS программы получают настоящие адреса");
        XrayConfigBuilder.NeedsBypassInbound(request with { Routing = RoutingSettings.Default }).ShouldBeFalse("«Весь трафик» — обхода нет");
        XrayConfigBuilder.NeedsBypassInbound(request with { Mode = ConnectionMode.Proxy }).ShouldBeFalse();

        var config = XrayConfigBuilder.Build(request, new TunLink(31000, TunKey, "198.51.100.20", BypassPort: 31001)).Config!;

        var bypass = config["inbounds"]!.AsArray().Single(i => i!["tag"]!.GetValue<string>() == XrayConfigBuilder.BypassTag)!;
        (bypass["listen"]!.GetValue<string>(), bypass["port"]!.GetValue<int>(), bypass["protocol"]!.GetValue<string>(), bypass["settings"]!["password"]!.GetValue<string>())
            .ShouldBe(("127.0.0.1", 31001, "shadowsocks", TunKey));
        bypass["sniffing"]!["destOverride"]!.AsArray().Select(d => d!.GetValue<string>()).ShouldContain("fakedns", "имя по адресу из пула");
        var first = config["routing"]!["rules"]![0]!;
        (first["inboundTag"]![0]!.GetValue<string>(), first["outboundTag"]!.GetValue<string>())
            .ShouldBe((XrayConfigBuilder.BypassTag, XrayConfigBuilder.DirectTag), "первым правилом: программа мимо туннеля — напрямую");

        XrayConfigBuilder.Build(request, new TunLink(31000, TunKey, "198.51.100.20")).Config!["inbounds"]!.AsArray()
            .ShouldNotContain(i => i!["tag"]!.GetValue<string>() == XrayConfigBuilder.BypassTag, "нет порта — нет входа");
        XrayConfigBuilder.Build(request with { Protection = ProtectionSettings.Default }, new TunLink(31000, TunKey, "198.51.100.20", BypassPort: 31001))
            .Config!["inbounds"]!.AsArray().ShouldNotContain(i => i!["tag"]!.GetValue<string>() == XrayConfigBuilder.BypassTag, "без FakeDNS — не нужен");
    }

    [Theory]
    [InlineData("vless", "2001:db8::1", "none", true)]
    [InlineData("vless", "[2001:db8::1]", "none", true)]
    [InlineData("vless", "vpn.example.com", "none", true)]
    [InlineData("vless", "vpn.example.com.", "none", true)]
    [InlineData("trojan", "vpn.example.com", "none", true)]
    [InlineData("vless", "vpn.example.com", "tls", false)]
    [InlineData("vless", "vpn.example.com", "reality", false)]
    [InlineData("vmess", "vpn.example.com", "none", false)]
    [InlineData("shadowsocks", "vpn.example.com", "none", false)]
    [InlineData("vless", "10.0.0.5", "none", false)]
    [InlineData("vless", "192.0.2.1", "none", false)]
    [InlineData("vless", "::ffff:192.168.1.5", "none", false)]
    [InlineData("vless", "fd00::5", "none", false)]
    [InlineData("vless", "[fd00::5]", "none", false)]
    [InlineData("vless", "nas.lan", "none", false)]
    [InlineData("vless", "nas.lan.", "none", false)]
    [InlineData("vless", "router.home.arpa", "none", false)]
    [InlineData("vless", "printer.local", "none", false)]
    [InlineData("vless", "NAS", "none", false)]
    [InlineData("vless", "lan.example.com", "none", true)]
    [InlineData("vless", "mylan", "none", false)]
    [InlineData("vless", "010.0.0.1", "none", true)]
    [InlineData("vless", "0177.0.0.1", "none", true)]
    public void Server_without_encryption_on_an_open_address_is_refused_as_xray_does(string protocol, string host, string security, bool refused)
    {
        var server = (protocol switch
        {
            "trojan" => Link("trojan/ws"),
            "vmess" => Link("vmess/ws-tls") with { Security = SecurityOptions.None },
            "shadowsocks" => Link("shadowsocks/sip002"),
            _ => Link("vless/ipv6-no-name"),
        }) with
        { Host = host };
        server = server with
        {
            Security = security switch
            {
                "tls" => new SecurityOptions(TransportSecurity.Tls, Sni: "vpn.example.com"),
                "reality" => Link("vless/reality-vision").Security,
                _ => SecurityOptions.None,
            },
        };

        XrayConfigBuilder.Unencrypted(server, host).ShouldBe(refused);
        var built = XrayConfigBuilder.Build(Request(server, ConnectionMode.Proxy));
        built.Rejection.ShouldBe(refused ? CoreRejection.Unencrypted : null,
            "VLESS и Trojan без TLS к открытому адресу — трафик шел бы открытым; Xray-core с 26.x такой выход не строит");
        XrayConfigBuilder.BuildProbe([server], [31500], ConnectionSettings.Default).Rejections.ShouldBe([built.Rejection], "и замер задержки");
    }

    [Fact]
    public void In_vpn_mode_the_rule_looks_at_the_address_xray_dials()
    {
        var byName = Link("vless/ipv6-no-name") with { Host = "vpn.example.com" };

        XrayConfigBuilder.Build(Request(byName), new TunLink(31000, TunKey, "10.0.0.5")).Rejection
            .ShouldBeNull("имя открытое, но Xray соединяется с адресом в своей сети — как у Xray, решает адрес в конфиге");
        XrayConfigBuilder.Build(Request(Link("vless/ipv6-no-name") with { Host = "nas.lan" }), new TunLink(31000, TunKey, "2001:db8::20"))
            .Rejection.ShouldBe(CoreRejection.Unencrypted, "имя частное, а разрешилось в открытый адрес");
    }

    [Fact]
    public void Server_socket_is_bound_to_the_outside_interface_in_vpn_mode_and_skips_the_tunnel()
    {
        // Решение 533: без привязки соединение Xray с сервером заходило в TUN и второй раз шло через sing-box.
        var tun = new TunLink(31000, TunKey, "198.51.100.20", Outside: "eth9");
        static JsonNode? Sockopt(JsonObject config, string tag) => Outbound(config, tag)["streamSettings"]?["sockopt"];

        var vless = XrayConfigBuilder.Build(Request(Link("vless/reality-vision")), tun).Config.ShouldNotBeNull();
        Sockopt(vless, XrayConfigBuilder.ProxyTag)!["interface"]!.GetValue<string>().ShouldBe("eth9");

        // Фрагментация TLS: сокет создает выход фрагментации — привязан он, а выход к серверу дозванивается через него.
        var fragmented = XrayConfigBuilder.Build(Request(Link("vless/reality-vision"), connection: ConnectionSettings.Default with { TlsFragment = true }), tun)
            .Config.ShouldNotBeNull();
        Sockopt(fragmented, XrayConfigBuilder.ProxyTag)!["dialerProxy"]!.GetValue<string>().ShouldBe(XrayConfigBuilder.FragmentTag);
        Sockopt(fragmented, XrayConfigBuilder.ProxyTag)!["interface"].ShouldBeNull();
        Sockopt(fragmented, XrayConfigBuilder.FragmentTag)!["interface"]!.GetValue<string>().ShouldBe("eth9");

        // WireGuard: своих настроек потока не было — привязка их заводит, сокет UDP Xray берет из них.
        var wireguard = XrayConfigBuilder.Build(Request(Link("wireguard/basic")), tun).Config.ShouldNotBeNull();
        Sockopt(wireguard, XrayConfigBuilder.ProxyTag)!["interface"]!.GetValue<string>().ShouldBe("eth9");

        // Ретранслятор Hysteria2 и TUIC: выход к нему — 127.0.0.1, привязка сломала бы петлю. Интерфейс не узнан — привязки нет.
        var relayed = XrayConfigBuilder.Build(Request(Link("hysteria2/obfs-insecure")), tun, relay: new RelayLink(31500, "relay-user", "relay-pass"))
            .Config.ShouldNotBeNull();
        Outbound(relayed, XrayConfigBuilder.ProxyTag)["streamSettings"].ShouldBeNull();
        Sockopt(XrayConfigBuilder.Build(Request(Link("vless/reality-vision")), tun with { Outside = null }).Config.ShouldNotBeNull(),
            XrayConfigBuilder.ProxyTag).ShouldBeNull();
        // Сервер на самой машине: сокет на внешнем адаптере до петли не дозвонился бы (долгий прогон VPN на Windows).
        foreach (var local in new[] { "127.0.0.1", "::1" })
        {
            Sockopt(XrayConfigBuilder.Build(Request(Link("vless/reality-vision")), tun with { ServerAddress = local }).Config.ShouldNotBeNull(),
                XrayConfigBuilder.ProxyTag).ShouldBeNull(local);
        }

        Sockopt(Build(Link("vless/reality-vision"), ConnectionMode.Proxy), XrayConfigBuilder.ProxyTag).ShouldBeNull("в режиме прокси TUN нет");
    }

    private static JsonObject Build(
        ServerDefinition server,
        ConnectionMode mode = ConnectionMode.Vpn,
        ProtectionSettings? protection = null,
        ConnectionSettings? connection = null,
        RoutingSettings? routing = null)
    {
        var result = XrayConfigBuilder.Build(Request(server, mode, protection, connection, routing));
        result.Rejection.ShouldBeNull();
        return result.Config.ShouldNotBeNull();
    }

    private static CoreRequest Request(
        ServerDefinition server,
        ConnectionMode mode = ConnectionMode.Vpn,
        ProtectionSettings? protection = null,
        ConnectionSettings? connection = null,
        RoutingSettings? routing = null) =>
        new(server, mode, protection ?? ProtectionSettings.Default, connection ?? ConnectionSettings.Default, routing ?? RoutingSettings.Default);

    private static JsonNode Outbound(JsonObject config, string tag) =>
        config["outbounds"]!.AsArray().Single(o => o!["tag"]!.GetValue<string>() == tag)!;

    private static string Strategy(JsonObject config) => config["routing"]!["domainStrategy"]!.GetValue<string>();

    private static string DirectStrategy(JsonObject config)
    {
        var direct = Outbound(config, XrayConfigBuilder.DirectTag);
        direct["settings"]!["domainStrategy"].ShouldBeNull("Xray 26.10.21 объявил параметр freedom.domainStrategy устаревшим");
        return direct["streamSettings"]!["sockopt"]!["domainStrategy"]!.GetValue<string>();
    }

    /// <summary>Распознавание первого входа; destOverride — через запятую.</summary>
    private static (bool Enabled, string DestOverride, bool MetadataOnly, bool RouteOnly) Sniffing(JsonObject config)
    {
        var sniffing = config["inbounds"]![0]!["sniffing"]!;
        return (sniffing["enabled"]!.GetValue<bool>(), string.Join(',', sniffing["destOverride"]!.AsArray().Select(d => d!.GetValue<string>())),
            sniffing["metadataOnly"]?.GetValue<bool>() ?? false, sniffing["routeOnly"]!.GetValue<bool>());
    }

    /// <summary>Серверы DNS: адрес, а у сервера для своих имен — «адрес → имена» (и только для них: skipFallback).</summary>
    private static List<string> Servers(JsonObject config) =>
    [
        .. config["dns"]!["servers"]!.AsArray().Select(s => s is JsonObject named
            ? $"{named["address"]!.GetValue<string>()} → {string.Join(",", named["domains"]!.AsArray().Select(d => d!.GetValue<string>()))}"
                + (named["skipFallback"]!.GetValue<bool>() ? string.Empty : " и для остальных")
            : s!.GetValue<string>()),
    ];

    private static readonly string[] MustBeLocal =
    [
        "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10", "127.0.0.0/8", "192.0.2.0/24", "198.51.100.0/24",
        "203.0.113.0/24", "224.0.0.0/4", "fc00::/7", "fe80::/10", "ff00::/8", "::1/128",
    ];

    // Правило локальной сети в Rules: первым адресом списка.
    private static readonly string Local = "ip:" + XrayConfigBuilder.LocalNetworks[0];

    private static List<(string Condition, string Outbound)> Rules(JsonObject config) =>
    [
        .. config["routing"]!["rules"]!.AsArray().Select(r => (
            r!["ip"] is JsonArray ip ? "ip:" + ip[0]!.GetValue<string>()
                : r["domain"] is JsonArray domain ? "domain:" + domain[0]!.GetValue<string>()
                : r["port"] is { } port ? "port:" + port.GetValue<string>()
                : "inbound:" + string.Join(',', r["inboundTag"]!.AsArray().Select(t => t!.GetValue<string>())),
            r["outboundTag"]!.GetValue<string>())),
    ];

    /// <summary>Настоящий DNS раньше FakeDNS: имена проверки сети Windows и имя сервера, если он задан именем.</summary>
    private static string NcsiNames(ServerDefinition server) =>
        $"{XrayConfigBuilder.DefaultDns} → domain:msftncsi.com,domain:msftconnecttest.com"
        + (System.Net.IPAddress.TryParse(server.Host.Trim('[', ']'), out _) ? string.Empty : ",full:" + server.Host);

    internal static ServerDefinition Link(string name) =>
        LinkParser.Parse(File.ReadAllText(Path.Combine(Links, name + ".txt")).Trim()).Server.ShouldNotBeNull(name);

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PrivateGateway.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Не найден корень репозитория");
    }
}
