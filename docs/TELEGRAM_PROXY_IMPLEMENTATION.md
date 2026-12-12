# Отчёт о нативной интеграции Telegram Proxy

Дата: 5 ноября 2026. Локальная версия Desktop: 0.4.0. Изменения не закоммичены и не опубликованы. Посторонняя папка .opencode/ сохранена; tracked zapret/ не изменён.

## Основа переноса и архитектура

[Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy/tree/2085861957070eeea07990a522b29f42e5230210), коммит 2085861957070eeea07990a522b29f42e5230210, MIT. Перенесены obfuscated init, SHA-256 derivation, AES-256-CTR, signed/test DC, relay init, двунаправленное перешифрование, transport framing (abridged/intermediate/padded), основные WS/DC tables и fallback Worker → CfProxy (включая HTTP/2 media) → TCP. Поведение CfProxy дополнительно синхронизировано с тегом [v1.12.0](https://github.com/Flowseal/tg-ws-proxy/tree/v1.12.0), коммит 3fc8b9ee984fc36f52d59b2323735dc8d681864d: fallback TLS → plain HTTP, cooldown и выбор режима.

Core определяет контракты и настройки. Новая библиотека Zapret.TelegramProxy содержит только сетевое ядро. Infrastructure сохраняет настройки атомарно с DPAPI CurrentUser. Desktop предоставляет отдельный ViewModel, страницу, компактный статус на главной и подменю существующего трея. Единственный исполняемый процесс Telegram Proxy — сам Desktop. Модуль не управляет SCM, winws, WinDivert, hosts или firewall.

## Реализованные возможности и различия

Работают локальный сервер 127.0.0.1, параллельные клиенты, таймауты и лимиты, отмена/освобождение ресурсов, сериализованные start/stop/restart/dispose, error/starting/stopping/running/stopped состояния, backoff прямых маршрутов и отдельные таймауты/cooldown CF-попыток. Автозапуск требует явного сохранённого opt-in. Secret генерируется криптографически, скрыт в UI, копируется по действию пользователя, защищён при хранении и не экспортируется. Ссылка всегда использует фактически работающую конфигурацию. Изменение сохранённых параметров не подменяет действующее подключение до перезапуска.

Все четыре основных сетевых маршрута реализованы, однако полного соответствия всем оптимизациям и серверным режимам Python-версии нет. Не перенесены WS prewarm/pooling, общие H2-lanes, полная история/replay/lane rotation, публичный Fake TLS/masking listener, HAProxy header и force-test-DC переключатель. Test DC автоматически распознаётся из MTProto init. H2 имеет ограниченное восстановление последнего небольшого encrypted-запроса; длительные media-сценарии требуют проверки с аккаунтом. Insecure fronting с отключением hostname verification намеренно исключён. Локальный TLS listener не нужен для dd-ссылки и loopback-сценария. Автоматического получения доменов с GitHub и отдельного updater нет. Пользовательские Worker-домены поддерживаются; развёртывание Worker и его проверка в чужой инфраструктуре не выполнялись.

## Проверка

Среда: Windows x64, .NET SDK 10.0.401, Avalonia 12.1.3. Restore и Release build успешны, предупреждений и ошибок сборки нет.

- Zapret.TelegramProxy.Tests: 42 теста — NIST AES-CTR, init, неправильные DC/secret, packet boundaries/fragmentation, ограничения, отмена/занятый порт/гонки/restart/dispose, real loopback TCP relay, TLS/WebSocket/H2 через локальный Kestrel, отклонение недоверенного сертификата, fallback/backoff, DPAPI/JSON/links.
- Zapret.Desktop.Tests: 217 тестов, из них 7 новых proxy-сценариев. Проверены темы, статусы, реальные команды, действующая конфигурация при сохранении новых настроек, opt-in автозапуска, secret regeneration, трей-модель и независимость от Zapret. Последнее небольшое исправление отображения secret повторно проверено всеми 7 proxy-тестами.
- Zapret.Core.Tests: 236 тестов. В одном параллельном прогоне существующий CancellationStopsPowerShellBeforeReturningWithTheIpSetRestored получил IOException при удалении временного каталога. Отдельный тест и полный повтор Core прошли; его логика и assertions не ослаблялись. Шесть release safety-проверок проходят.
- Реальный req_pq_multi → resPQ с совпадающим nonce подтверждён отдельно через WebSocket, CfProxy WebSocket, CfProxy HTTP/2 (media DC4) и прямой TCP. Аккаунт Telegram и пользовательский трафик не использовались.
- Снимки страницы и раскрытых настроек просмотрены в светлой/тёмной теме на 1440×900 и 1200×800. Это headless Avalonia render; native Windows tray и системное завершение Windows автоматически не проверены.

Реальный Telegram Desktop с аккаунтом не проверялся. Ручные оставшиеся проверки: сообщения, медиа, крупные файлы, звонки; пользовательский Worker; tray hide/show, повторный экземпляр и завершение Windows. Успешные protocol/unit-тесты не объявляются подтверждением этих сценариев.

## Обнаруженные и устранённые проблемы

- В занятом по умолчанию порте 1443 тесты выявили необходимость изолированных портов; production показывает понятную ошибку и разрешает повторный запуск.
- Конкурентный restart/dispose сериализован целиком, остановка ожиданий ограничена; отменённая инициализация освобождает listener.
- Неактуальный secret в раскрытых настройках после первого запуска исправлен; активная ссылка сохраняет запущенные параметры при последующем сохранении новых.
- Штатный ClientWebSocket обслуживает masking/control/fragmentation/handshake, SocketsHttpHandler связывает заданный IP с исходным hostname/SNI без ослабления TLS.
- Windows Schannel в локальных тестах потребовал загрузку тестового сертификата через PFX; доверие задано только тестовому HttpHandler, системное хранилище сертификатов не менялось.
- Исправлена внесённая при редактировании ошибка PowerShell release-скрипта; существующий ранний отказ при изменённом zapret/ подтверждён всеми шестью сценариями.
- Упаковка bin/*.exe сужена до winws.exe; дополнительно запрещены TgWsProxy*, Python, временные .py/.pyc/.pyo и telegram-proxy.json. Оригинальная лицензия Flowseal обязательна.

## Новые файлы

- src/Zapret.Core/TelegramProxyContracts.cs
- src/Zapret.TelegramProxy/Zapret.TelegramProxy.csproj
- src/Zapret.TelegramProxy/TelegramProxyServer.cs
- src/Zapret.TelegramProxy/Security/AesCtr.cs
- src/Zapret.TelegramProxy/MtProto/ObfuscatedTransport.cs
- src/Zapret.TelegramProxy/MtProto/PacketFraming.cs
- src/Zapret.TelegramProxy/Routing/DcRoutes.cs
- src/Zapret.TelegramProxy/Routing/UpstreamConnector.cs
- src/Zapret.TelegramProxy/Transport/Upstream.cs
- src/Zapret.TelegramProxy/Transport/Http2Upstream.cs
- src/Zapret.Infrastructure/TelegramProxySettingsStore.cs
- src/Zapret.Desktop/TelegramProxyViewModel.cs
- src/Zapret.Desktop/TelegramProxyView.cs
- src/Zapret.Desktop/TelegramProxyTrayMenu.cs
- tests/Zapret.TelegramProxy.Tests/Zapret.TelegramProxy.Tests.csproj
- tests/Zapret.TelegramProxy.Tests/ProtocolTests.cs
- tests/Zapret.TelegramProxy.Tests/RoutingTests.cs
- tests/Zapret.TelegramProxy.Tests/ServerTests.cs
- tests/Zapret.TelegramProxy.Tests/TransportTests.cs
- tests/Zapret.TelegramProxy.Tests/SettingsTests.cs
- tests/Zapret.Desktop.Tests/TelegramProxyTests.cs
- licenses/TG-WS-Proxy-LICENSE.txt
- docs/TELEGRAM_PROXY.md
- docs/TELEGRAM_PROXY_IMPLEMENTATION.md
- docs/releases/v0.4.0.md

## Изменённые файлы

- ZapretDesktop.slnx: новый модуль и тестовый проект.
- src/Zapret.Desktop/App.cs: DI, единый трей, shutdown.
- src/Zapret.Desktop/MainViewModel.cs: отдельный proxy ViewModel, init/logging.
- src/Zapret.Desktop/MainWindow.cs: навигация, shutdown, событие UI.
- src/Zapret.Desktop/HomeView.cs: компактный статус.
- src/Zapret.Desktop/ManagementViews.cs: авторство и остановка при обновлении Desktop.
- src/Zapret.Desktop/FluentIcons.cs: векторная иконка.
- src/Zapret.Desktop/Zapret.Desktop.csproj: reference, версия, исключения runtime.
- src/Zapret.Infrastructure/Zapret.Infrastructure.csproj: официальный DPAPI пакет 10.0.0.
- tests/Zapret.Desktop.Tests/LifecycleTests.cs: опциональная инъекция proxy в fixture.
- tests/Zapret.Core.Tests/ReleasePackagingTests.cs: эквивалентная assertion с полным текстом причины сбоя.
- scripts/Build-Release.ps1: executable allowlist, запреты и обязательная лицензия.
- README.md, ARCHITECTURE.md, THIRD_PARTY_NOTICES.md, docs/README-release.md: upstream, архитектура, инструкция и лицензирование.

Исходная MIT LICENSE Desktop сохранена. Полный исходный copyright и текст лицензии TG WS Proxy скопированы без изменения. Основные материалы: [инструкция](TELEGRAM_PROXY.md), [архитектура](../ARCHITECTURE.md), [уведомления](../THIRD_PARTY_NOTICES.md).

## Локальный выпуск

ZIP: ZapretDesktop-v0.4.0-win-x64.zip в каталоге проверки release-final-0.4.0. Self-contained single-file Windows x64; внешний прокси/Python отсутствуют, лицензия Flowseal включена. SHA-256: cb7386d4719d9fb3d2144c88c6886c44a4271b91dfe5d2ae40109d035a82dc57.

GitHub Release, тег, push и публикация не выполнялись.

## Окончательная проверка

Заключительная команда dotnet test ZapretDesktop.slnx -c Release --no-build -m:1 успешно завершена: Core 236/236, Desktop 217/217, TelegramProxy 42/42 — всего 495 тестов, без ошибок и пропусков. Restore/build также успешны, build — 0 warnings/0 errors. После последнего изменения страницы повторены 7 proxy UI-тестов.

Независимая проверка ZIP: 79 записей, только Zapret.Desktop.exe (50 425 996 байт) и zapret/bin/winws.exe из EXE; Python/TgWsProxy/секреты отсутствуют. Содержимое TG-WS-Proxy-LICENSE.txt точно совпадает с оригинальным текстом. SHA ZIP подтверждён release-скриптом.

## Уточнение интерфейса по пользовательским замечаниям

- Узнаваемый самолётик Telegram отображается монохромным вектором в цвете остальных иконок; круг и фирменный градиент не используются. Геометрия взята из оригинального SVG, сохранённого в Assets/telegram-logo.svg.
- Статус TG Proxy повторяет общий StatusPill Zapret: прямоугольная подложка, точка, верхний регистр, те же размеры и шрифт. Дополнительно есть строка состояния в нижней части бокового меню.
- Ключ всегда виден. Круговая кнопка справа обновляет ключ и перезапускает работающий сервер на прежнем порту. Сохранённые, но ещё не применённые параметры сохраняются отдельно; ошибка записи не меняет работающий ключ. Удалены кнопки копирования и чекбоксы показа/подтверждения ключа.
- Датацентры редактируются по одному правилу на строку, формат номер:IPv4. Удалены повторяющиеся и избыточные пояснения.
- На главной вместо отдельной верхней строки — соседние карточки доступности сервисов и Telegram Proxy. На узком окне они располагаются друг под другом. Кнопка проверки находится в заголовке карточки; в Telegram показаны реальные соединения и счётчики трафика.
- Добавлены проверки смены активного ключа, сохранения неактивного порта, отказа записи, видимого поля, построчных DC, идентичного оформления статусов и компоновки на 1440, 1200 и 890 px в обеих темах.

Окончательная проверка UI-правок: полный набор Desktop — 225/225; после последнего исправления темы/контура иконки — повторные 15/15 Telegram Proxy UI-сценариев. В общем последовательном прогоне также прошли Core 236/236 и TelegramProxy 42/42 (всего 503). Проверены снимки в обеих темах, включая ширины 1440, 1200 и 890 px; git diff --check чист, tracked zapret/ не изменён. Дополнительные новые файлы: src/Zapret.Desktop/TelegramMark.cs и src/Zapret.Desktop/Assets/telegram-logo.svg.

Актуальный локальный ZIP с UI-правками находится в release-ui-refined-0.4.0/ZapretDesktop-v0.4.0-win-x64.zip. SHA-256: 9ff6654450975248feeb8e91cf9efee747ce89d2c8743d77ddd2d1414b6f94be. Он заменяет предыдущую проверочную сборку для ручного просмотра интерфейса. Публикация не выполнялась.

## Исправление ошибок соединений и плотности карточки

Исправлены две ошибки обработки: ошибка отдельного клиента сохранялась в глобальном LastError сервера и затем повторно примешивалась к INFO-статусу; при EOF клиента отмена второго pump могла породить WebSocketException и заменить успешное завершение либо исходную причину сбоя. Новый DuplexRelay сохраняет первый результат и отдельно наблюдает исход второго направления. Уже возникшие ошибки не подавляются, ошибки программирования также остаются ошибками.

В Snapshot отдельно хранятся ConnectionErrors, RejectedConnections, LastConnectionError и время события. Diagnostic доставляет WARN один раз с DC, маршрутом и направлением; listener LastError отвечает только за состояние сервера. Сохраняются типизированные TLS/HTTP/TCP/WS-причины, без сырых удалённых сообщений, ключей и payload. Исправлен счётчик маршрутов при сбое отправки relay init. Настоящие предупреждения доступны в журнале и статистике.

Главная карточка Telegram Proxy теперь имеет ширину 360 px, выравнивается по верхнему краю и использует обычный StackPanel вместо растянутой средней строки Grid. Отступы от рамки, статусного индикатора и заголовка проверяются автоматически; поля имеют интервалы 4 px.

Добавлены DuplexRelayTests, ConnectionIssueTests, ConnectionDiagnosticsTests и UI-проверка разделения предупреждений/ошибок сервера.

Результаты исправления диагностики: restore/build успешны, 0 warnings/0 errors; полный последовательный прогон — Core 236/236, Desktop 226/226, TelegramProxy 53/53, всего 515. Реальные анонимные req_pq_multi → resPQ снова подтверждены через WebSocket, CfProxy WS, CfProxy HTTP/2 и TCP; после остановки каждого сеанса connectionErrors=0, rejected=0. Это проверка протокольного обмена, а не аккаунта Telegram Desktop. Снимки compact-карточки проверены в обеих темах; ширина 360 px, внешние отступы 20 px, внутренние интервалы 4 px.

Актуальный ZIP: release-errors-layout-0.4.0/ZapretDesktop-v0.4.0-win-x64.zip. SHA-256: 64b43149eb0982e27ac230b62701ac0ac9746205b361c85a94858b6c456c42f3. git diff --check чист, tracked zapret/ не изменён, публикации не было.


## Адаптивная карточка, операции и повторяющиеся WARN

Текущие названия UI: «Telegram прокси» и «TG Прокси активен»; регистр прямоугольного StatusPill совпадает с Zapret. В двух колонках карточки доступности и прокси имеют одинаковую высоту; при ширине окна ниже 1100 px прокси занимает всю ширину следующей строки. Отступы остаются в существующих токенах Engineering. В карточке кнопка настроек использует штатную иконку, а остановка повторяет красное оформление и размер основной кнопки. Индикатор ActionButton сохраняется при навигации во время операции.

Минимальная высота с Telegram — 740 px; авторы и версии видны, навигация не перекрывает нижний блок. Проверены переходы одной и той же Window через 1440, 1200, 1100, 1099 и 890 px и обратно, обе темы, исходные отступы и расположение кнопок.

ViewModel публикует progress/success/error для запуска, остановки, сохранения и смены ключа в существующую нижнюю строку сообщений. Повторная инициализация не запускает автозапуск заново и не дублирует подписки журнала.

DiagnosticCoalescer оставляет первое предупреждение каждого типа, сводит одинаковые события за 30 секунд в строку с числом дополнительных повторов, сохраняет отдельные DC/этапы/маршруты/причины и ограничивает число хранимых типов 64. Остановка записывает накопленные повторы и сбрасывает таймер; Dispose освобождает таймер. Счётчики и последняя ошибка соединения обновляются для каждого события. Это сокращает повторяющийся журнал, но не объявляет реальные сетевые сбои исправленными. Добавлены детерминированные проверки окна, количества повторов, flush/dispose, разных причин и ограниченной памяти, loopback-проверка пяти неверных клиентов и повторного старта.

Проверка последней правки: .NET SDK 10.0.401; dotnet build ZapretDesktop.slnx -c Release — 0 warnings/0 errors. Полный последовательный dotnet test ZapretDesktop.slnx -c Release --no-build -m:1: Core 236/236, Desktop 229/229, TelegramProxy 57/57 — всего 522 без ошибок и пропусков. Снимки в telegram-ui-responsive просмотрены: обе темы, ширины 1440/1200/890, границы 1100/1099 и минимальная высота 740; индикатор остановки и нижнее сообщение видны. Проверка актуальна для headless Avalonia; взаимодействия реального Telegram Desktop с аккаунтом этим прогоном не проверялись.

## Синхронизация CF-маршрутов с upstream v1.12.0

Причина правки: с 16 ноября 2026 часть TLS-подключений к CF-доменам перестала устанавливаться. Прежний C#-порт пытался подключиться только по `wss://:443`, а единственный 8-секундный бюджет на всё семейство доменов записывал отмену последней попытки как ошибку домена и включал backoff 30–3600 секунд. Upstream v1.12.0 (коммит 3fc8b9ee984fc36f52d59b2323735dc8d681864d) уже умел откатываться на `ws://:80`.

Перенесено в `Routing/UpstreamConnector.cs` и новый `Routing/CfProxyHealth.cs`:

- отключение режима только для пары «домен + TLS/plain» на 30 секунд; успешный режим увеличивает счётчик и в следующий раз проверяется первым, `cf_prefers_tls()` = TLS-успехи ≥ plain-успехи;
- чередование TLS/plain при таймаутах и отдельные таймауты попыток 3/3/5/5/10 секунд вместо общего 8-секундного бюджета; после пяти таймаутов семейство завершается;
- отмена попытки вызывающим кодом не создаёт cooldown домена; non-timeout ошибка не отправляет домен в длительный backoff;
- для одного заданного CF-домена вторая попытка идёт в противоположном режиме, как в `connect_cf_domains`;
- Worker после TLS-таймаута повторяется по HTTP; успешный режим запоминается;
- HTTP/2 для media используется только при `cf_prefers_tls()` и включённом CfProxy; после успешного plaintext media идёт через обычный CF WebSocket. `Transport/Upstream.cs` принимает схему и порт, поэтому plaintext использует штатный `ws://`.

Тесты: `RoutingTests` проверяют порядок TLS → plain, отдельные порты/схемы, 30-секундный cooldown и повтор после него, отсутствие cooldown при отмене, пропуск HTTP/2 при plaintext-предпочтении и Worker HTTP-fallback. `TransportTests` добавляют реальный plaintext WebSocket через локальный Kestrel. Полный прогон в чистом worktree HEAD с наложенными изменениями: `dotnet test ZapretDesktop.slnx -c Release -m:1` — Core 304/304, Desktop 245/245, TelegramProxy 63/63, всего 612, без ошибок и пропусков. В рабочем каталоге пользователя полный прогон блокируется обновлённым `zapret` 1.10.4: удалён tracked `zapret/LICENSE.txt`, а Core-тесты читают изменённые `service.bat`/`utils/test zapret.ps1`; это не связано с правкой прокси. Для ручной проверки собран отдельный ZIP с текущим `zapret` (winws2 + lua), без запуска release-скрипта: `dist/ZapretDesktop-v0.5.2-tgcf-test.zip`, SHA-256 `970a6abc73c37929dfec00bfe476a45235a9edea8296afdf788a157e9a06b81b`. Реальный Telegram Desktop с аккаунтом после этой правки не проверялся; требуются сообщения, медиа, звонки и смена сети.
