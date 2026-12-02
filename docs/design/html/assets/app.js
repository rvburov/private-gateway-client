// Интерактивность HTML-макета: рамки устройств, значки, островок со щитом, переходы, тумблеры, сегменты, флажки,
// диалоги, листы, меню, вкладки, тосты и состояния защиты. Без библиотек и без сети: страницы открываются двойным
// щелчком (file://). Экран один и тот же на всех устройствах — меняются только рамка ОС, шрифт и поля.
(function () {
  "use strict";

  var BOARDS = [
    { file: "01-main.html", n: 1, title: "Главная", group: "Основные экраны" },
    { file: "02-servers.html", n: 2, title: "Серверы", group: "Основные экраны" },
    { file: "03-import.html", n: 3, title: "Добавить профиль", group: "Основные экраны" },
    { file: "04-settings.html", n: 4, title: "Настройки", group: "Основные экраны" },
    { file: "05-protection.html", n: 5, title: "Защита и утечки", group: "Основные экраны" },
    { file: "06-advanced.html", n: 6, title: "Подключение и ядро", group: "Основные экраны" },
    { file: "07-diagnostics.html", n: 7, title: "Проверка и логи", group: "Основные экраны" },
    { file: "08-tray.html", n: 8, title: "Меню в трее + подменю", group: "Основные экраны" },
    { file: "09-states.html", n: 9, title: "Состояния главного экрана", group: "Основные экраны" },
    { file: "10-onboarding.html", n: 10, title: "Вход и первый запуск", group: "Дополнительные экраны и сценарии" },
    { file: "11-server-card.html", n: 11, title: "Карточка сервера", group: "Дополнительные экраны и сценарии" },
    { file: "12-subscriptions.html", n: 12, title: "Профили и списки серверов", group: "Дополнительные экраны и сценарии" },
    { file: "13-routing.html", n: 13, title: "Маршрутизация", group: "Дополнительные экраны и сценарии" },
    { file: "14-backup.html", n: 14, title: "Резервная копия", group: "Дополнительные экраны и сценарии" },
    { file: "15-about.html", n: 15, title: "О программе и обновление", group: "Дополнительные экраны и сценарии" },
    { file: "16-errors.html", n: 16, title: "Ошибки", group: "Дополнительные экраны и сценарии" },
    { file: "17-main-variants.html", n: 17, title: "Главная: прокси и вход в Wi-Fi", group: "Дополнительные экраны и сценарии" },
    { file: "18-dialogs.html", n: 18, title: "Диалоги подтверждения", group: "Дополнительные экраны и сценарии" },
    { file: "19-notifications.html", n: 19, title: "Уведомления: какие бывают", group: "Дополнительные экраны и сценарии" },
    { file: "20-platforms.html", n: 20, title: "Окно на Windows, macOS, Linux", group: "Особенности ОС" },
    { file: "21-platform-specifics.html", n: 21, title: "Трей, строка меню и установка службы по ОС", group: "Особенности ОС" },
    { file: "22-notify-os.html", n: 22, title: "Уведомления на Windows, macOS, Linux", group: "Особенности ОС" },
    { file: "23-ds-foundations.html", n: 23, title: "Дизайн-система: основы", group: "Дизайн-система" },
    { file: "24-ds-components.html", n: 24, title: "Дизайн-система: компоненты", group: "Дизайн-система" },
    { file: "25-mobile-main.html", n: 25, title: "Мобильные: главный экран", group: "Мобильные состояния и система" },
    { file: "26-mobile-system.html", n: 26, title: "Android и iOS: системные окна и технологии", group: "Мобильные состояния и система" },
  ];
  var DEVICES = [
    { id: "windows", title: "Windows" }, { id: "macos", title: "macOS" }, { id: "linux", title: "Linux" },
    { id: "android", title: "Android" }, { id: "ios", title: "iOS" },
  ];
  var SECTIONS = [
    { id: "design-system", title: "Дизайн-система", heading: "Дизайн-система Private Gateway", description: "Общие цвета, шрифты, размеры, значки, карточки, элементы управления и состояния для всех платформ." },
    { id: "desktop", title: "Десктоп", heading: "Десктоп", description: "Общие экраны Windows, macOS и Linux. Переключатель ОС меняет рамку и платформенные особенности; отдельные доски показывают их рядом." },
    { id: "android", title: "Android", heading: "Android", description: "Экраны приложения Android, мобильные состояния, системные разрешения и уведомления. Общие правила оформления — в дизайн-системе." },
    { id: "ios", title: "iOS", heading: "iOS", description: "Экраны приложения iOS, мобильные состояния, системные разрешения и уведомления. Общие правила оформления — в дизайн-системе." },
  ];
  // Экраны островка: «Главная», «Серверы», «Проверка», «Настройки» (IslandNav программы)
  var NAV = [
    { id: "home", file: "01-main.html", icon: "Nav.Home", title: "Главная" },
    { id: "servers", file: "02-servers.html", icon: "Nav.Servers", detail: "Nav.Servers.Detail", title: "Серверы" },
    null,
    { id: "check", file: "07-diagnostics.html", icon: "Nav.Check", detail: "Nav.Check.Detail", title: "Проверка" },
    { id: "settings", file: "04-settings.html", icon: "Nav.Settings", detail: "Nav.Settings.Detail", title: "Настройки" },
  ];
  // Подпись под щитом и знак в щите по состоянию (ProtectionViewModel.Label и Mark)
  var STATE = {
    connected: { label: "Защищено", mark: "Mark.Ok" },
    connecting: { label: "Подключение", mark: "Mark.Wait" },
    reconnecting: { label: "Подключение", mark: "Mark.Wait" },
    blocked: { label: "Блокировка", mark: "Mark.Alert" },
    strict: { label: "Блокировка", mark: "Mark.Alert" },
    error: { label: "Ошибка", mark: "Mark.Alert" },
    off: { label: "Выключено", mark: "Mark.Off" },
    proxy: { label: "Прокси", mark: "Mark.Alert" },
    filter: { label: "Фильтр сайтов", mark: "Mark.Alert" },
    paused: { label: "Пауза", mark: "Mark.Alert" },
    leak: { label: "Утечка IP", mark: "Mark.Alert" },
  };
  var CONNECT_MS = 1400;
  // Слова ОС, которые программа подставляет сама (AppInfo.OsName, FirewallName, SecretStoreName, «О программе»):
  // <span data-os-word="name">Windows</span> на рамке macOS станет «macOS»
  var OS = {
    windows: { name: "Windows", place: "компьютере", apps: "Браузеры, терминал, Git, фоновые службы", firewall: "брандмауэром Windows", engine: "Windows Filtering Platform", store: "Windows DPAPI", build: "Windows 11 · x64" },
    macos: { name: "macOS", place: "компьютере", apps: "Браузеры, терминал, Git, фоновые службы", firewall: "брандмауэром macOS (pf)", engine: "pf", store: "Связка ключей macOS", build: "macOS 15 · arm64" },
    linux: { name: "Linux", place: "компьютере", apps: "Браузеры, терминал, Git, фоновые службы", firewall: "правилами nftables", engine: "nftables", store: "Secret Service", build: "Linux · x64" },
    android: { name: "Android", place: "устройстве", apps: "Приложения, браузеры и фоновые задачи", firewall: "системой Android («Блокировать подключения без VPN»)", engine: "«Блокировать подключения без VPN» в настройках Android",
      store: "Android Keystore", build: "Android 15 · arm64" },
    ios: { name: "iOS", place: "устройстве", apps: "Приложения, браузеры и фоновые задачи", firewall: "системой iOS (includeAllNetworks)", engine: "includeAllNetworks", store: "Связка ключей iOS", build: "iOS 18 · arm64" },
  };
  var OS_GROUPS = { desktop: ["windows", "macos", "linux"], phone: ["android", "ios"] };

  // DNS десктопа разделяет выбранную настройку, состояние правил и ограниченный сетевой замер.
  // Мобильные экраны пока сохраняют прежние подписи (docs/design/mobile-parity.md).
  var DNS_DESKTOP = {
    dnsTitle: "Правила DNS",
    dnsProxyTitle: "DNS прокси",
    dnsOk: "применены",
    dnsOff: "не применены",
    dnsPaused: "на паузе",
    dnsPartial: "только прокси",
    dnsDefault: "По умолчанию: Cloudflare",
    dnsCustomNote: "IP-адрес или адрес DoH (https://…). Публичный DNS в режиме VPN используется через туннель; частный DNS может использовать разрешенный прямой путь в локальную сеть.",
    dnsAuto: "Автотест DNS и IP, результат — на главной.",
    dnsInfoOk: "Служба сообщает о примененных правилах DNS. Это состояние правил, а не проверка всех DNS-запросов браузера. Результат отдельной сетевой пробы — на «Проверке».",
    dnsInfoOff: "DNS-защита по этому снимку не применена. Каким DNS фактически пользуется браузер, это состояние не определяет.",
    dnsInfoPaused: "Защита на паузе: обычный DNS может идти вне VPN. Это состояние не подтверждает защиту запросов браузера.",
    dnsInfoProxy: "DNS выбран для ядра прокси. Этот режим не перехватывает DNS всей системы; браузер и другие приложения могут использовать отдельное разрешение имен.",
    dnsMode: "Выбранный DNS использует ядро VPN. Обычные запросы DNS системы перехватываются туннелем с учетом прямых исключений.",
    dnsBlock: "Запрет обычного DNS вне туннеля с учетом разрешенных исключений. Применение защиты сообщает служба; это не проверка всех DoH/DoT-запросов браузера.",
    dnsFake: "Подставные адреса помогают ядру восстановить имя сайта. Реальное разрешение имен остается: FakeDNS не делает DNS невидимым внешнему тесту и может влиять на совместимость программ.",
  };
  var DNS_PHONE = {
    dnsTitle: "DNS скрыт",
    dnsProxyTitle: "DNS скрыт",
    dnsOk: "запросы в туннеле",
    dnsOff: "видит провайдер",
    dnsPaused: "у провайдера",
    dnsPartial: "частично",
    dnsDefault: "Из профиля",
    dnsCustomNote: "IP-адрес или адрес DoH (https://…). Запросы идут через туннель.",
    dnsAuto: "Автотест DNS и IP, результат — на главной.",
    dnsInfoOk: "Провайдер не видит, какие сайты вы открываете: запросы имен идут через туннель.",
    dnsInfoOff: "Провайдер не видит, какие сайты вы открываете: запросы имен идут через туннель.",
    dnsInfoPaused: "Провайдер не видит, какие сайты вы открываете: запросы имен идут через туннель.",
    dnsInfoProxy: "Провайдер не видит, какие сайты вы открываете: запросы имен идут через туннель.",
    dnsMode: "Куда уходят запросы адресов сайтов.",
    dnsBlock: "Запросы мимо туннеля отбрасываются, и LLMNR, NetBIOS: устройства сети — по адресу или .local.",
    dnsFake: "Быстрее, но может ломать некоторые программы.",
  };
  // Имя устройства в карточке «Аккаунт» (доски 4, 18): десктоп — имя компьютера (Environment.MachineName),
  // Android — Build.MANUFACTURER + " " + Build.MODEL; на iOS входа пока нет (mobile-parity.md).
  var DEVICE_NAME = { windows: "DESKTOP-7K2Q4MA", macos: "MacBook-Air", linux: "work-laptop", android: "Google Pixel 8", ios: "iPhone · iOS 17.5" };
  Object.keys(OS).forEach(function (id) {
    OS[id].device = DEVICE_NAME[id];
    Object.assign(OS[id], OS_GROUPS.desktop.indexOf(id) >= 0 ? DNS_DESKTOP : DNS_PHONE);
    // Заголовок сбоя: на телефоне службы нет — «Ошибка защиты» (DECISIONS.md, п. 21.5).
    OS[id].errorTitle = OS_GROUPS.desktop.indexOf(id) >= 0 ? "Ошибка службы" : "Ошибка защиты";
    // Блок при обрыве: на Windows — и почему сеть пишет «Нет подключения к Интернету» (check.ks.text.windows, 2026-11-05).
    OS[id].ksInfo = id === "windows"
      ? "Если связь с сервером пропадет, интернет остановится, а не пойдет напрямую. Пока VPN не подключен, Windows пишет у сети «Нет подключения к Интернету»: это блок закрыл ее проверку сети, сама сеть в порядке."
      : "Если связь с сервером пропадет, интернет остановится, а не пойдет напрямую.";
  });

  var params = new URLSearchParams(location.search);
  var device = DEVICES.some(function (d) { return d.id === params.get("device"); }) ? params.get("device") : "windows";
  var board = BOARDS.filter(function (b) { return location.pathname.endsWith("/" + b.file); })[0];
  var section = SECTIONS.some(function (s) { return s.id === params.get("section"); }) ? params.get("section") : deviceSection(device);
  section = boardSection(board, section);
  device = sectionDevice(section, device);
  var thumb = params.get("thumb") === "1";
  var SVGNS = "http://www.w3.org/2000/svg";

  function icon(name, detail, stroke) {
    var svg = document.createElementNS(SVGNS, "svg");
    svg.setAttribute("viewBox", "0 0 24 24");
    svg.setAttribute("class", "pg-icon");
    svg.setAttribute("aria-hidden", "true");
    [name, detail].forEach(function (key) {
      if (!key) { return; }
      var d = (window.PG_ICONS || {})[key];
      if (!d) { console.warn("Нет значка " + key); return; }
      var path = document.createElementNS(SVGNS, "path");
      path.setAttribute("d", d);
      path.setAttribute("stroke-width", stroke || "1.8");
      svg.appendChild(path);
    });
    return svg;
  }

  function renderIcons(root) {
    root.querySelectorAll("i[data-icon]").forEach(function (el) {
      var svg = icon(el.dataset.icon, el.dataset.detail, el.dataset.stroke);
      if (el.className) { svg.setAttribute("class", "pg-icon " + el.className); }
      if (el.dataset.size) { svg.style.width = svg.style.height = el.dataset.size + "px"; }
      if (el.dataset.role) { svg.dataset.role = el.dataset.role; }
      el.replaceWith(svg);
    });
  }

  function deviceSection(dev) {
    return dev === "android" || dev === "ios" ? dev : "desktop";
  }

  function boardSection(target, preferred) {
    if (!target) { return preferred; }
    if (target.n === 23 || target.n === 24) { return "design-system"; }
    if (target.n === 8 || target.n >= 20 && target.n <= 22) { return "desktop"; }
    if (target.n >= 25 && preferred !== "android" && preferred !== "ios") { return "android"; }
    return preferred === "design-system" ? "desktop" : preferred;
  }

  function sectionDevice(id, dev) {
    if (id === "android" || id === "ios") { return id; }
    return id === "design-system" || dev === "android" || dev === "ios" ? "windows" : dev;
  }

  function sectionBoards(id) {
    return BOARDS.filter(function (b) {
      if (id === "design-system") { return b.n === 23 || b.n === 24; }
      if (id === "desktop") { return b.n <= 22; }
      return (b.n <= 19 && b.n !== 8) || b.n >= 25;
    });
  }

  function withDevice(file, dev) {
    var target = BOARDS.filter(function (b) { return file.endsWith(b.file); })[0];
    var targetSection = boardSection(target, dev ? deviceSection(dev) : section);
    return file + "?section=" + targetSection + "&device=" + sectionDevice(targetSection, dev || device);
  }

  function appendSections(bar, prefix) {
    var links = document.createElement("div");
    links.className = "pg-section-tabs";
    links.setAttribute("role", "group");
    links.setAttribute("aria-label", "Разделы макета");
    SECTIONS.forEach(function (s) {
      var a = document.createElement("a");
      a.href = prefix + "index.html?section=" + s.id + "&device=" + sectionDevice(s.id, device);
      a.textContent = s.title;
      if (s.id === section) { a.setAttribute("aria-current", "page"); }
      links.appendChild(a);
    });
    bar.appendChild(links);
  }

  function appendDesktopPicker(host, file) {
    if (section !== "desktop") { return; }
    var label = document.createElement("label");
    label.className = "pg-device-picker";
    label.textContent = "Операционная система";
    var select = document.createElement("select");
    select.className = "btn-select";
    DEVICES.slice(0, 3).forEach(function (d) {
      var option = document.createElement("option");
      option.value = d.id;
      option.textContent = d.title;
      option.selected = d.id === device;
      select.appendChild(option);
    });
    select.addEventListener("change", function () { location.href = withDevice(file, select.value); });
    label.appendChild(select);
    host.appendChild(label);
  }

  // Форма островка — как IslandGeometry.Path программы: выступ под щит по центру
  function islandPath(width, side) {
    var cx = width / 2, right = width - side;
    function n(v) { return Math.round(v * 100) / 100; }
    return "M" + (side + 26) + " 70 H" + n(cx - 63.5) + " A18 18 0 0 0 " + n(cx - 46.18) + " 56.91 A48 48 0 0 1 " + n(cx + 46.18) +
      " 56.91 A18 18 0 0 0 " + n(cx + 63.5) + " 70 H" + n(right - 26) + " A26 26 0 0 1 " + n(right) + " 96 V112 A26 26 0 0 1 " +
      n(right - 26) + " 138 H" + (side + 26) + " A26 26 0 0 1 " + side + " 112 V96 A26 26 0 0 1 " + (side + 26) + " 70 Z";
  }

  function buildIsland(el, frameDevice) {
    var active = el.dataset.active || "";
    el.innerHTML = "";
    var svg = document.createElementNS(SVGNS, "svg");
    var path = document.createElementNS(SVGNS, "path");
    svg.appendChild(path);
    el.appendChild(svg);
    var nav = document.createElement("div");
    nav.className = "pg-island-nav";
    NAV.forEach(function (item) {
      if (!item) {
        var label = document.createElement("div");
        label.className = "pg-island-state";
        label.dataset.role = "state-label";
        nav.appendChild(label);
        return;
      }
      var b = document.createElement("button");
      b.className = "btn-nav" + (item.id === active ? " active" : "");
      b.dataset.nav = item.file;
      b.setAttribute("aria-label", item.title);
      b.appendChild(icon(item.icon, item.detail, "1.7"));
      var t = document.createElement("span");
      t.textContent = item.title;
      b.appendChild(t);
      nav.appendChild(b);
    });
    el.appendChild(nav);
    var wrap = document.createElement("div");
    wrap.className = "power-wrap";
    wrap.innerHTML = '<button class="power" data-power aria-label="Включить защиту"></button>' +
      '<svg class="power-spin" viewBox="0 0 80 80"><circle cx="40" cy="40" r="38" stroke-dasharray="66 300" transform="rotate(-90 40 40)"/></svg>';
    el.appendChild(wrap);
    var sideVar = frameDevice === "android" || frameDevice === "ios" ? 14 : 12;
    function resize() {
      var w = el.clientWidth || 440;
      svg.setAttribute("viewBox", "0 0 " + w + " 150");
      path.setAttribute("d", islandPath(w, sideVar));
      if (frameDevice === "android") { updateAndroidIslandPadding(el.closest(".pg-app")); }
    }
    resize();
    new ResizeObserver(resize).observe(el);
  }

  // В HTML верхняя кромка контура на 22 px ниже SVG-box: меряем видимую геометрию, как внешний Box Compose.
  function updateAndroidIslandPadding(app) {
    if (!app || !app.isConnected) { return; }
    var bottom = app.getBoundingClientRect().bottom, top = bottom, found = false;
    app.querySelectorAll(".pg-island").forEach(function (island) {
      var path = island.querySelector("svg path"), power = island.querySelector(".power-wrap");
      if (!path || !path.getBoundingClientRect().height) { return; }
      top = Math.min(top, path.getBoundingClientRect().top, power.getBoundingClientRect().top);
      found = true;
    });
    if (!found) { return; }
    var gap = parseFloat(getComputedStyle(app).getPropertyValue("--pg-space-l"));
    app.style.setProperty("--android-island-content-padding", Math.ceil(bottom - top + gap) + "px");
    if (app.dataset.androidScroll === "end" && !app._scrollEndQueued) {
      app._scrollEndQueued = true;
      document.fonts.ready.then(function () {
        requestAnimationFrame(function () {
          app.querySelectorAll(".pg-page, .sv-scroll").forEach(function (page) { page.scrollTop = page.scrollHeight; });
        });
      });
    }
  }

  // Состояние защиты: щит, подпись под ним, знак, показ блоков [data-show-state]
  function applyState(root, state, options) {
    var frame = root.closest(".pg-frame");
    var android = frame && frame.dataset.device === "android";
    if (!android) {
      delete root.dataset.networkOffline;
    } else if (options && typeof options.offline === "boolean") {
      root.dataset.networkOffline = options.offline ? "true" : "false";
    }
    var offline = android && root.dataset.networkOffline === "true";
    root.dataset.state = state;
    var info = STATE[state] || STATE.off;
    root.querySelectorAll('[data-role="state-label"]').forEach(function (l) { l.textContent = info.label; });
    root.querySelectorAll(".power").forEach(function (b) {
      b.innerHTML = "";
      b.appendChild(icon("Shield", info.mark, "1.9"));
      b.setAttribute("aria-label", state === "off" ? "Включить защиту" : "Выключить защиту");
    });
    root.querySelectorAll("[data-state-mark]").forEach(function (holder) {
      holder.innerHTML = "";
      holder.appendChild(icon("Shield", info.mark, "1.9"));
    });
    root.querySelectorAll("[data-web-ip]").forEach(function (ip) {
      var measured = ["connected", "proxy", "filter", "off", "paused"].indexOf(state) >= 0;
      var scope = ip.closest("[data-reveal-scope]");
      var reveal = scope.querySelector("[data-reveal]");
      var visible = !reveal || reveal.dataset.revealed === "1";
      ip.textContent = measured ? (visible ? ip.dataset.plain : ip.dataset.masked) : "—";
      scope.querySelectorAll("[data-ip-country]").forEach(function (flag) { flag.hidden = !measured || !visible; });
    });
    root.querySelectorAll("[data-show-state]").forEach(function (el) {
      // Состояние туннеля может остаться Connected при потере сети: в строке это только выбранный профиль.
      var rowState = offline && state === "connected" && el.closest(".sv-row") ? "off" : state;
      el.hidden = el.dataset.showState.split(/\s+/).indexOf(rowState) < 0;
    });
    // Смена ОС в том же DOM снимает только собственные Android-замены, не меняя обычные строки других платформ.
    root.querySelectorAll(".sv-row > .segment").forEach(function (row) {
      var offlineConnection = android && offline && state === "connected";
      row.querySelectorAll(".sv-tag:not([data-show-state])").forEach(function (tag) {
        if (offlineConnection) {
          if (tag._onlineLabel === undefined) { tag._onlineLabel = tag.textContent; }
          tag.textContent = "выбран";
        } else if (tag._onlineLabel !== undefined) {
          tag.textContent = tag._onlineLabel;
          delete tag._onlineLabel;
        }
      });
      row.querySelectorAll(".latency.bad, .latency.down").forEach(function (latency) {
        if (offlineConnection) {
          if (!latency._onlineDisplay) {
            latency._onlineDisplay = { value: latency.style.getPropertyValue("display"), priority: latency.style.getPropertyPriority("display") };
          }
          latency.style.setProperty("display", "inline");
        } else if (latency._onlineDisplay) {
          if (latency._onlineDisplay.value) { latency.style.setProperty("display", latency._onlineDisplay.value, latency._onlineDisplay.priority); }
          else { latency.style.removeProperty("display"); }
          delete latency._onlineDisplay;
        }
      });
    });
  }

  // Подключение идет через «Подключение» (кольцо крутится), как в программе
  function connect(root) {
    applyState(root, "connecting");
    clearTimeout(root._connect);
    root._connect = setTimeout(function () { applyState(root, "connected"); }, CONNECT_MS);
  }

  function setState(root, state) {
    clearTimeout(root._connect);
    if (state === "connected") { connect(root); } else { applyState(root, state); }
  }

  // Платформа рамки: слова ОС и строки, которых на этой ОС нет (data-os="windows" — Hyper-V, data-os="desktop" — трей)
  function applyOs(root, dev) {
    var words = OS[dev] || OS.windows;
    root.querySelectorAll("[data-os-word]").forEach(function (el) {
      if (words[el.dataset.osWord]) { el.textContent = words[el.dataset.osWord]; }
    });
    root.querySelectorAll("[data-os-info]").forEach(function (el) {
      if (words[el.dataset.osInfo]) { el.dataset.info = words[el.dataset.osInfo]; }
    });
    root.querySelectorAll("[data-os-value]").forEach(function (el) {
      if (words[el.dataset.osValue]) { el.dataset.value = words[el.dataset.osValue]; }
    });
    root.querySelectorAll("[data-os]").forEach(function (el) {
      var list = [];
      el.dataset.os.split(/\s+/).forEach(function (k) { list = list.concat(OS_GROUPS[k] || [k]); });
      if (list.indexOf(dev) < 0) { el.hidden = true; }
    });
  }

  function frameFor(screen) {
    var dev = screen.dataset.device || device;
    var phone = dev === "android" || dev === "ios";
    var wrap = document.createElement("div");
    wrap.className = "pg-frame-wrap";
    if (screen.dataset.caption) {
      var cap = document.createElement("div");
      cap.className = "pg-frame-caption";
      cap.textContent = screen.dataset.caption;
      wrap.appendChild(cap);
    }
    var frame = document.createElement("div");
    frame.className = "pg-frame " + (phone ? "is-phone" : "is-window");
    frame.dataset.device = dev;
    if (dev === "android") { frame.dataset.androidNavigation = screen.dataset.androidNavigation || "gesture"; }
    if (!phone) {
      var bar = document.createElement("div");
      bar.className = "pg-titlebar";
      if (dev === "macos") {
        bar.innerHTML = '<span class="pg-traffic"><i></i><i></i><i></i></span><span class="pg-titlebar-text">Private Gateway</span>';
      } else if (dev === "linux") {
        bar.innerHTML = '<span class="pg-titlebar-text">Private Gateway</span><span class="pg-win-btn" aria-hidden="true"></span>';
        bar.lastChild.appendChild(icon("Close", null, "2.4"));
        bar.lastChild.firstChild.style.width = bar.lastChild.firstChild.style.height = "12px";
      } else {
        var logo = icon("Shield", "Mark.Ok", "2");
        logo.setAttribute("class", "pg-icon pg-titlebar-icon");
        bar.appendChild(logo);
        bar.insertAdjacentHTML("beforeend", '<span class="pg-titlebar-text">Private Gateway</span>' +
          '<span class="pg-win-btn" aria-hidden="true">&#8212;</span><span class="pg-win-btn off" aria-hidden="true">&#9633;</span>' +
          '<span class="pg-win-btn close" aria-hidden="true"></span>');
        var x = icon("Close", null, "1.6");
        x.style.width = x.style.height = "14px";
        bar.lastChild.appendChild(x);
      }
      frame.appendChild(bar);
    }
    var app = document.createElement("div");
    app.className = "pg-app";
    app.dataset.stateRoot = "";
    if (dev === "android" && screen.dataset.androidScroll) { app.dataset.androidScroll = screen.dataset.androidScroll; }
    app.innerHTML = '<div class="pg-blob"></div><div class="pg-glass"></div>';
    while (screen.firstChild) { app.appendChild(screen.firstChild); }
    if (screen.style.height) { app.style.height = screen.style.height; }
    frame.appendChild(app);
    if (phone) {
      var systemNavigation = dev === "android" && frame.dataset.androidNavigation === "buttons" ?
        '<div class="pg-system-buttons" aria-hidden="true"><span class="recent"></span><span class="home"></span><span class="back"></span></div>' : '<div class="pg-homebar"></div>';
      frame.insertAdjacentHTML("beforeend", '<div class="pg-statusbar"><span>9:41</span><span class="pg-statusbar-icons"></span></div>' +
        '<div class="pg-notch"></div>' + systemNavigation);
      var icons = frame.querySelector(".pg-statusbar-icons");
      icons.appendChild(icon("Net.Mobile", null, "2"));
      icons.appendChild(icon("Net.WiFi", null, "2"));
    }
    wrap.appendChild(frame);
    applyOs(app, dev);
    app.querySelectorAll("[data-external-proxy]").forEach(function (form) { updateExternalProxy(form, false); });
    app.querySelectorAll("[data-login]").forEach(updateLogin);
    app.querySelectorAll(".pg-island").forEach(function (island) { buildIsland(island, dev); });
    if (dev === "android") {
      new MutationObserver(function () { updateAndroidIslandPadding(app); })
        .observe(frame, { attributes: true, attributeFilter: ["data-android-navigation", "style"] });
    }
    applyState(app, screen.dataset.state || "connected");
    updateExternalProxyPower(app);
    if (screen.dataset.powerTarget) {
      app.querySelectorAll("[data-power]").forEach(function (power) {
        power.dataset.nav = screen.dataset.powerTarget;
        power.setAttribute("aria-label", screen.dataset.powerLabel);
      });
      app.querySelectorAll('[data-role="state-label"]').forEach(function (label) {
        label.textContent = screen.dataset.powerLabel;
        if (screen.dataset.powerLabelKey) { label.dataset.uiText = screen.dataset.powerLabelKey; }
      });
    }
    return wrap;
  }

  function buildToolbar() {
    var board = BOARDS.filter(function (b) { return location.pathname.endsWith("/" + b.file); })[0];
    var bar = document.createElement("nav");
    bar.className = "pg-toolbar";
    var title = document.createElement("span");
    title.className = "pg-toolbar-title";
    title.textContent = board ? board.n + " · " + board.title : document.title;
    bar.appendChild(title);
    appendSections(bar, "../");
    var tools = document.createElement("div");
    tools.className = "pg-board-tools";
    appendDesktopPicker(tools, board ? board.file : location.pathname.split("/").pop());
    var all = document.createElement("a");
    all.href = withDevice("../index.html");
    all.textContent = "Все экраны раздела";
    tools.appendChild(all);
    if (board) {
      var boards = sectionBoards(section);
      var i = boards.indexOf(board);
      if (i > 0) { tools.insertAdjacentHTML("beforeend", '<a href="' + withDevice(boards[i - 1].file) + '">‹ ' + boards[i - 1].n + "</a>"); }
      if (i >= 0 && i < boards.length - 1) { tools.insertAdjacentHTML("beforeend", '<a href="' + withDevice(boards[i + 1].file) + '">' + boards[i + 1].n + " ›</a>"); }
    }
    bar.appendChild(tools);
    return bar;
  }

  function closeAll(app) {
    app.querySelectorAll(".scrim, .sheet, .dialog, .popup").forEach(function (el) { el.classList.remove("is-open"); });
  }

  function open(app, id, trigger) {
    var el = app.querySelector("#" + CSS.escape(id)) || document.getElementById(id);
    if (!el) { console.warn("Нет элемента " + id); return; }
    if (!el.classList.contains("popup")) {
      app.querySelectorAll(".popup").forEach(function (p) { p.classList.remove("is-open"); });
      var scrim = app.querySelector(":scope > .scrim");
      if (!scrim) {
        scrim = document.createElement("div");
        scrim.className = "scrim";
        scrim.dataset.close = "";
        app.appendChild(scrim);
      }
      scrim.style.zIndex = el.classList.contains("dialog") ? "65" : "50";
      scrim.classList.add("is-open");
    } else if (trigger) {
      // Меню — на 8 под кнопкой, у правого края кнопки; не помещается вниз — над кнопкой
      var a = app.getBoundingClientRect(), t = trigger.getBoundingClientRect();
      el.style.right = Math.max(8, a.right - t.right) + "px";
      el.style.left = "auto";
      el.style.bottom = "auto";
      el.style.top = (t.bottom - a.top + 8) + "px";
      el._trigger = trigger;
      el.classList.add("is-open");
      if (el.offsetHeight + t.bottom - a.top + 8 > app.clientHeight - 8) {
        el.style.top = Math.max(8, t.top - a.top - 8 - el.offsetHeight) + "px";
      }
      return;
    }
    el.classList.add("is-open");
  }

  function toast(app, text) {
    var t = app.querySelector(":scope > .toast");
    if (!t) {
      t = document.createElement("div");
      t.className = "toast";
      app.appendChild(t);
    }
    t.textContent = text;
    t.classList.add("is-open");
    clearTimeout(t._timer);
    t._timer = setTimeout(function () { t.classList.remove("is-open"); }, 1800);
  }

  function setSwitch(sw, on) {
    sw.classList.toggle("on", on);
    sw.setAttribute("aria-checked", on ? "true" : "false");
    // На десктопе строгий режим сбрасывается вместе с Kill Switch, повторное включение его не возвращает.
    if (!on && sw.hasAttribute("data-ks") && !sw.closest(".is-phone")) {
      sw.closest(".pg-page").querySelectorAll("[data-needs-ks]").forEach(function (strict) { setSwitch(strict, false); });
    }
  }

  // Форма внешнего прокси — только демонстрация состояний. Данные остаются в полях страницы;
  // макет не соединяется с прокси и не сохраняет учетные данные в localStorage или журнал.
  function updateExternalProxy(form, edited) {
    form.querySelectorAll("[data-proxy-auth-fields]").forEach(function (fields) {
      fields.hidden = form.dataset.auth !== "password";
    });
    var collapsed = form.dataset.configured === "1" && form.dataset.editing !== "1";
    var editor = form.querySelector("[data-proxy-editor]");
    var summary = form.querySelector("[data-proxy-collapsed]");
    if (editor && summary) { editor.hidden = collapsed; summary.hidden = !collapsed; }
    form.querySelectorAll("[data-proxy-encryption]").forEach(function (note) {
      note.hidden = (form.dataset.protocol === "https" ? "tls" : "plain") !== note.dataset.proxyEncryption;
    });
    var error = form.querySelector("[data-proxy-error]");
    if (error) { error.hidden = true; error.textContent = ""; }
    var state = form.querySelector("[data-proxy-state]");
    if (state) { state.textContent = edited ? form.dataset.stateDraft : form.dataset.configured === "1" ? form.dataset.stateSaved : form.dataset.stateEmpty; }
    var app = form.closest(".pg-app");
    if (app) { updateExternalProxyPower(app); }
  }

  function updateExternalProxyPower(app) {
    var form = app.querySelector("[data-external-proxy]");
    if (!form || form.hidden) { return; }
    var missing = app.querySelector('[data-mode="proxy"].on') && form.dataset.configured !== "1";
    app.querySelectorAll("[data-power]").forEach(function (power) {
      if (missing) { power.dataset.nav = "04-settings.html"; power.setAttribute("aria-label", form.dataset.powerConfigure); }
      else {
        delete power.dataset.nav;
        power.setAttribute("aria-label", app.dataset.state === "off" ? "Включить защиту" : "Выключить защиту");
      }
    });
    app.querySelectorAll('[data-role="state-label"]').forEach(function (label) {
      label.textContent = missing ? form.dataset.powerLabel : (STATE[app.dataset.state] || STATE.off).label;
      if (missing) { label.dataset.uiText = "externalProxy.power.label"; } else { delete label.dataset.uiText; }
    });
  }

  // Форма входа (доска 10): «Войти» доступна, когда заполнены почта, пароль и код — 6 цифр (pattern) или резервный
  // код, как CanSignIn десктопа и LoginUi.ready Android. Введенное остается в полях страницы: макет его не отправляет и не хранит.
  function updateLogin(form) {
    var ready = Array.prototype.every.call(form.querySelectorAll("input[data-login-field]"), function (input) {
      return input.pattern ? new RegExp("^(?:" + input.pattern + ")$").test(input.value) : input.value.trim().length > 0;
    });
    form.querySelectorAll("[data-login-submit]").forEach(function (submit) { submit.disabled = !ready; });
  }

  function saveExternalProxy(form) {
    if (form.dataset.saving === "1") { return; }
    var host = form.querySelector('[data-proxy-input="host"]').value.trim();
    var port = form.querySelector('[data-proxy-input="port"]').value;
    var hostValid = host.length > 0 && !/[\\/?#@\s]/.test(host);
    try {
      var address = host.indexOf(":") >= 0 && host[0] !== "[" ? "[" + host + "]" : host;
      if (hostValid) { new URL("https://" + address + ":1/"); }
    } catch (_) { hostValid = false; }
    var failure = !hostValid ? form.dataset.errorHost
      : !/^\d+$/.test(port) || Number(port) < 1 || Number(port) > 65535 ? form.dataset.errorPort
      : form.dataset.auth === "password" && (!form.querySelector('[data-proxy-input="username"]').value || !form.querySelector('[data-proxy-input="password"]').value)
        ? form.dataset.errorCredentials : null;
    if (failure) {
      var error = form.querySelector("[data-proxy-error]");
      error.textContent = failure;
      error.hidden = false;
      error.scrollIntoView({ block: "nearest" });
      return;
    }
    form.dataset.saving = "1";
    form.querySelectorAll("input, button").forEach(function (control) { control.disabled = true; });
    var save = form.querySelector("[data-proxy-save]");
    save.textContent = form.dataset.busy;
    form.querySelector("[data-proxy-state]").textContent = form.dataset.stateBusy;
    // Короткая имитация ожидания показывает IsBusy редактора; настоящего обращения к хранилищу здесь нет.
    setTimeout(function () {
      form.dataset.configured = "1";
      delete form.dataset.editing;
      delete form.dataset.saving;
      form.querySelectorAll("input, button").forEach(function (control) { control.disabled = false; });
      save.textContent = form.dataset.save;
      updateExternalProxy(form, false);
    }, 350);
  }

  function onClick(e) {
    var el = e.target.closest("button, a, [data-nav], [data-open], [data-close], [data-goto], [data-set-state], [data-toast], " +
      "[data-reveal], [data-spin], [data-remove], [data-power], .check, .segment, .switch, .tab, .fav");
    if (!el) { return; }
    var app = el.closest(".pg-app");
    if (app) { lastApp = app; }
    if (el.disabled || el.classList.contains("disabled")) { return; }
    if (el.matches("[data-nav]")) {
      e.preventDefault();
      location.href = withDevice(el.dataset.nav);
      return;
    }
    if (!app) { return; }
    if (el.matches("[data-proxy-edit]")) {
      var proxyEditor = el.closest("[data-external-proxy]");
      proxyEditor.dataset.editing = "1";
      updateExternalProxy(proxyEditor, false);
      return;
    }
    if (el.matches("[data-proxy-save]")) { saveExternalProxy(el.closest("[data-external-proxy]")); return; }
    if (el.matches("[data-close]")) { closeAll(app); }
    if (el.matches("[data-confirm-yes]")) {
      // «Да» в диалоге: отложенное действие (тумблер, сегмент, пункт меню) и свои действия кнопки
      var pending = app._pending;
      app._pending = null;
      closeAll(app);
      if (pending) { pending(); }
      if (el.dataset.setState) { setState(app, el.dataset.setState); }
      if (el.dataset.remove) { remove(app, el.dataset.remove); }
      if (el.dataset.toast) { toast(app, el.dataset.toast); }
      return;
    }
    if (el.matches("[data-close]")) { app._pending = null; }
    if (el.matches("[data-power]")) {
      // Щит: выключено, ошибка, блокировка, утечка — подключить; пауза — продолжить; иначе выключить
      var root = el.closest("[data-state-root]");
      var s = root.dataset.state;
      if (s === "off" || s === "error" || s === "blocked" || s === "strict" || s === "leak" || s === "paused") {
        connect(root);
      } else { setState(root, "off"); }
      return;
    }
    if (el.matches("[data-set-state]")) {
      setState(el.closest("[data-state-root]"), el.dataset.setState);
    }
    if (el.classList.contains("switch")) {
      var turnOn = !el.classList.contains("on");
      var confirm = turnOn ? el.dataset.confirmOn : el.dataset.confirmOff;
      if (confirm) {
        app._pending = function () { setSwitch(el, turnOn); };
        open(app, confirm);
      } else { setSwitch(el, turnOn); }
      return;
    }
    if (el.classList.contains("segment")) {
      var group = el.closest(".segments");
      var apply = function () {
        group.querySelectorAll(".segment").forEach(function (s) {
          s.classList.toggle("on", s === el);
          s.setAttribute("aria-checked", s === el ? "true" : "false");
        });
        var form = app.querySelector("[data-external-proxy]");
        if (el.dataset.mode === "proxy" && form && !form.hidden && form.dataset.configured !== "1"
            && ["connected", "proxy", "connecting", "reconnecting"].indexOf(app.dataset.state) >= 0) {
          setState(app, "off");
        }
        updateExternalProxyPower(app);
      };
      if (el.dataset.confirm && !el.classList.contains("on")) {
        app._pending = apply;
        open(app, el.dataset.confirm);
      } else { apply(); }
      return;
    }
    if (el.classList.contains("check")) { el.classList.toggle("on"); return; }
    if (el.classList.contains("fav")) { el.classList.toggle("on"); return; }
    if (el.classList.contains("tab")) {
      var tabs = el.closest(".tabs");
      tabs.querySelectorAll(".tab").forEach(function (t) { t.classList.toggle("on", t === el); });
      if (el.dataset.panel) {
        app.querySelectorAll("[data-tab-panel]").forEach(function (p) {
          p.style.display = p.dataset.tabPanel === el.dataset.panel ? "" : "none";
        });
      }
      return;
    }
    if (el.classList.contains("btn-chip")) {
      var was = el.classList.contains("selected");
      el.closest(".chips").querySelectorAll(".btn-chip").forEach(function (c) { c.classList.remove("selected"); });
      var info = app.querySelector("[data-chip-info]");
      if (!was) {
        el.classList.add("selected");
        if (info) {
          info.querySelector("[data-chip-title]").textContent = el.querySelector(".chip-title").textContent;
          info.querySelector("[data-chip-text]").textContent = el.dataset.info || "";
          info.style.display = "";
        }
      } else if (info) { info.style.display = "none"; }
      return;
    }
    if (el.matches(".popup .btn-option")) {
      // Пункт меню: становится текущим, его текст — в подписи кнопки-владельца (или в [data-select-label] экрана)
      var popup = el.closest(".popup");
      var choose = function () {
        if (el.dataset.value === undefined) { return; }
        popup.querySelectorAll(".btn-option").forEach(function (o) { o.classList.toggle("current", o === el); });
        var owner = popup._trigger || app.querySelector('[data-open="' + popup.id + '"]');
        var label = (owner && owner.querySelector("[data-select-label]")) ||
          (owner && owner.closest(".card, .setting, .pg-row") || app).querySelector("[data-select-label]");
        if (label && el.dataset.value) { label.textContent = el.dataset.value; }
        if (popup.dataset.proxyForm) {
          var form = app.querySelector('[data-external-proxy="' + popup.dataset.proxyForm + '"]');
          if (form) { form.dataset[popup.dataset.proxyField] = el.dataset.proxyChoice; updateExternalProxy(form, true); }
        }
      };
      popup.classList.remove("is-open");
      if (el.dataset.confirm) {
        app._pending = function () { choose(); if (el.dataset.toast) { toast(app, el.dataset.toast); } };
        open(app, el.dataset.confirm);
        return;
      }
      choose();
      if (el.dataset.open) { open(app, el.dataset.open); }
      if (el.dataset.setState) { setState(app, el.dataset.setState); }
      if (el.dataset.toast) { toast(app, el.dataset.toast); }
      return;
    }
    if (el.matches("[data-open]")) {
      var target = app.querySelector("#" + CSS.escape(el.dataset.open));
      if (target && target.classList.contains("popup") && target.classList.contains("is-open")) {
        target.classList.remove("is-open");
      } else { open(app, el.dataset.open, el); }
    }
    if (el.matches("[data-spin]")) {
      var spinning = el.querySelector(".pg-icon");
      if (spinning && !spinning.classList.contains("spin")) {
        spinning.classList.add("spin");
        setTimeout(function () { spinning.classList.remove("spin"); }, 1500);
      }
    }
    if (el.matches("[data-reveal]")) {
      var scope = el.closest("[data-reveal-scope]") || app;
      var shown = el.dataset.revealed === "1";
      el.dataset.revealed = shown ? "0" : "1";
      var measured = ["connecting", "reconnecting", "blocked", "strict", "error"].indexOf(app.dataset.state) < 0;
      scope.querySelectorAll("[data-masked]").forEach(function (m) {
        m.textContent = m.hasAttribute("data-web-ip") && !measured ? "—" : shown ? m.dataset.masked : m.dataset.plain;
      });
      scope.querySelectorAll("[data-ip-country]").forEach(function (flag) {
        flag.hidden = shown || !measured;
      });
      // Пароль входа: поле показывает введенное или точки (тип поля), как «глаз» у пароля в программе
      scope.querySelectorAll("input[data-reveal-input]").forEach(function (input) { input.type = shown ? "password" : "text"; });
      // Значок — состояние, как MaskIcon программы: IP скрыт — глаз зачеркнут. У пароля — действие (data-icon-hidden/-shown)
      el.innerHTML = "";
      el.appendChild(icon(shown ? (el.dataset.iconHidden || "EyeOff") : (el.dataset.iconShown || "Eye"), null, "2"));
      el.firstChild.style.width = el.firstChild.style.height = (el.dataset.revealSize || "18") + "px";
      if (el.hasAttribute("aria-pressed")) { el.setAttribute("aria-pressed", shown ? "false" : "true"); }
      else { el.setAttribute("aria-label", shown ? "Показать IP" : "Скрыть IP"); }
    }
    if (el.matches("[data-remove]") && !el.matches("[data-confirm-yes]")) { remove(app, el.dataset.remove); }
    if (el.matches("[data-toast]")) { toast(app, el.dataset.toast); }
    if (el.matches("[data-goto]")) {
      app.querySelectorAll("[data-page]").forEach(function (p) { p.hidden = p.dataset.page !== el.dataset.goto; });
    }
  }

  // Убрать строку («Удалить» подписку, сервер): selector ищется в этом экране
  function remove(app, selector) {
    app.querySelectorAll(selector).forEach(function (r) { r.hidden = true; });
  }

  var lastApp = null;

  // Щелчок мимо меню закрывает его — только в том экране, где щелкнули; кнопка-владелец меню сама его переключает
  function closeOnOutside(e) {
    var app = e.target.closest && e.target.closest(".pg-app");
    if (!app) { return; }
    app.querySelectorAll(".popup.is-open").forEach(function (p) {
      if (p.contains(e.target)) { return; }
      var owner = e.target.closest("[data-open]");
      if (owner && owner.dataset.open === p.id) { return; }
      p.classList.remove("is-open");
    });
  }

  function init() {
    var body = document.body;
    if (body.dataset.gallery !== undefined) { buildGallery(); return; }
    body.classList.add("pg-board");
    if (!thumb) { body.insertBefore(buildToolbar(), body.firstChild); }
    else { body.style.padding = "16px"; }
    renderIcons(document);
    document.querySelectorAll("[data-platform-device]").forEach(function (el) {
      el.hidden = el.dataset.platformDevice !== device;
    });
    if (board && board.n === 26) {
      var column = device === "ios" ? 3 : 2;
      document.querySelectorAll(".ms-tech tr").forEach(function (row) {
        Array.prototype.forEach.call(row.children, function (cell, i) { cell.hidden = i !== 0 && i !== column; });
      });
    }
    document.querySelectorAll(".pg-screens").forEach(function (holder) {
      holder.classList.add("pg-frames");
      Array.prototype.slice.call(holder.querySelectorAll(":scope > .pg-screen")).forEach(function (screen) {
        if (board && board.n >= 25 && screen.dataset.device && screen.dataset.device !== device) {
          screen.remove(); return;
        }
        if (screen.dataset.os) {
          var allowed = [];
          screen.dataset.os.split(/\s+/).forEach(function (id) { allowed = allowed.concat(OS_GROUPS[id] || [id]); });
          if (allowed.indexOf(screen.dataset.device || device) < 0) { screen.remove(); return; }
        }
        holder.replaceChild(frameFor(screen), screen);
      });
    });
    document.addEventListener("click", function (e) { closeOnOutside(e); onClick(e); });
    // Прокрутка страницы закрывает открытые меню, как в программе и в системных списках (просьба пользователя 2026-11-05):
    // меню у кнопки выбора не едет вместе со страницей поверх нижнего меню.
    document.addEventListener("scroll", function (e) {
      var page = e.target.closest && e.target.closest(".pg-page");
      var app = page && page.closest(".pg-app");
      if (!app) { return; }
      app.querySelectorAll(".popup.is-open").forEach(function (p) {
        if (!p.contains(e.target)) { p.classList.remove("is-open"); }
      });
    }, true);
    document.addEventListener("input", function (e) {
      var form = e.target.closest && e.target.closest("[data-external-proxy]");
      if (form) { updateExternalProxy(form, true); }
      var login = e.target.closest && e.target.closest("[data-login]");
      if (login) { updateLogin(login); }
    });
    document.addEventListener("keydown", function (e) {
      if (e.key === "Escape" && lastApp) { lastApp._pending = null; closeAll(lastApp); }
      // Enter в поле формы входа — «Войти», если она доступна
      var login = e.key === "Enter" && e.target.matches && e.target.matches("input") && e.target.closest("[data-login]");
      var submit = login && login.querySelector("[data-login-submit]");
      if (submit && !submit.disabled) { e.preventDefault(); submit.click(); }
    });
  }

  function buildGallery() {
    var body = document.body;
    body.classList.add("pg-board");
    var bar = document.createElement("nav");
    bar.className = "pg-toolbar";
    bar.innerHTML = '<span class="pg-toolbar-title">Private Gateway — макет v1.1 (HTML)</span>';
    appendSections(bar, "");
    body.insertBefore(bar, body.firstChild);
    var host = document.querySelector("[data-gallery-host]") || body;
    var info = SECTIONS.filter(function (s) { return s.id === section; })[0];
    var heading = document.createElement("h1");
    heading.className = "pg-gallery-title t-h1";
    heading.textContent = info.heading;
    host.appendChild(heading);
    var description = document.createElement("p");
    description.className = "pg-board-note";
    description.textContent = info.description;
    host.appendChild(description);
    appendDesktopPicker(host, "index.html");
    var group = null, grid = null;
    sectionBoards(section).forEach(function (b) {
      if (b.group !== group) {
        group = b.group;
        var h = document.createElement("h2");
        h.className = "pg-gallery-group t-title";
        h.textContent = group;
        host.appendChild(h);
        grid = document.createElement("div");
        grid.className = "pg-gallery";
        host.appendChild(grid);
      }
      var a = document.createElement("a");
      a.href = withDevice("boards/" + b.file);
      a.innerHTML = '<div class="pg-thumb"><iframe loading="lazy" tabindex="-1" title=""></iframe></div><span class="t-strong"></span>';
      var title = b.n === 25 ? "Главная: мобильные состояния" : b.n === 26 ? "Системные окна и технологии" : b.title;
      var preview = a.querySelector("iframe");
      preview.src = withDevice("boards/" + b.file) + "&thumb=1";
      preview.title = title + " — " + info.title;
      a.querySelector("span").textContent = b.n + " · " + title;
      grid.appendChild(a);
    });
  }

  window.PG = { boards: BOARDS, icon: icon, applyState: applyState, setState: setState, toast: toast };
  if (document.readyState === "loading") { document.addEventListener("DOMContentLoaded", init); } else { init(); }
})();
