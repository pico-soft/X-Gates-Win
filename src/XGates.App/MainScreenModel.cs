using XGates.Core.Compat;
using XGates.Core.Crash;
using XGates.Core.Monitor;
using XGates.Core.Net;
using XGates.Core.Platform;
using XGates.Core.Service;
using XGates.Core.Settings;
using XGates.Core.Subscription;
using XGates.Core.Update;
using XGates.Core.Xray;
using XGates.Core.Xray.Link;
using static XGates.App.UiFormat;

namespace XGates.App;

/// <summary>Строка списка серверов — всё, что рисует ServerRow (Kotlin), уже посчитанное.</summary>
public sealed record ServerRowInfo(
    ServerProfile profile,
    string key,
    string name,
    bool isActive,
    int number,              // номер в «Живых» (1-based); 0 = не показывать
    double? speedMbps,
    bool? speedFull,         // true полный, false минимальный («≈»), null легаси (= полный)
    string speedAge,
    int? pingMs,
    string pingAge,
    string caption,
    bool paused);

/// <summary>Плашка активного сервера — аргументы StatusBox (Kotlin), уже посчитанные.</summary>
public sealed record StatusInfo(
    bool running,
    bool verified,
    string ipText,
    string statusLine,
    string? serverName,
    int serverNumber,
    string? subtitle,
    double? speedMbps,
    int? pingMs,
    string pingAge,
    double? uploadMbps,
    double? directDownMbps,
    double? tunnelDownMbps,
    double? tunnelUpMbps,
    long liveMeasuredAtMs,
    double? flowDownMbps,    // сколько идёт через туннель сейчас: потребление, не скорость
    double? flowUpMbps,
    long flowAtMs,
    bool speedMeasuring,     // проба идёт сейчас; иначе «замеряю» на плашке было бы неправдой
    bool tunnelOk,
    bool hidden,
    bool locationHidden,
    bool blocked,
    bool problem,
    string message,
    bool paused);

/// <summary>Снимок «Главной» для отрисовки (неизменяемый; пересчитывается из состояния модели).</summary>
public sealed record MainSnapshot(
    StatusInfo status,
    IReadOnlyList<ServerRowInfo> alive,
    IReadOnlyList<ServerRowInfo> prevMeasured,
    IReadOnlyList<ServerRowInfo> all,
    int hiddenCount,
    string locationQuery,
    LocationMode locationMode,
    int locationPendingCount,
    IReadOnlyList<string> availableLocations,
    int locationMatchCount,
    string locationStatus,
    bool noProtocolsAllowed,
    IReadOnlyList<Protocol> hiddenLiveProtocols,
    string hiddenLiveHint,      // «Есть живые серверы, скрытые фильтром протоколов (…): N. Нажмите, чтобы показать их.»
    bool serversEmpty,
    bool sourcesEmpty,
    bool fullTesting,
    bool refreshingSubs,
    bool checking,
    string checkStatus,
    string subStatus,
    bool showCrashBanner,
    (int code, string name)? updateBanner,
    bool whiteListModeActive,
    bool stopWordsSuspended,
    string modeLine,
    EnableSourcesPrompt? enablePrompt,   // «Нет живых серверов — включить выключенные источники?» (AppRoot Kotlin)
    string remeasureStatus,
    bool remeasuring);

/// <summary>Диалог деталей сервера (ServerDetailDialog Kotlin): строки «ключ — значение» и состояние кнопок.</summary>
public sealed record ServerDetails(
    string name,
    IReadOnlyList<(string key, string value)> rows,
    bool hasCustomName,
    bool blockedByKey,
    bool blockedByWord,
    bool paused,
    string pauseHint,
    string blockHint);

/**
 * «Главная» — порт состояния и обработчиков BootScreen (MainActivity.kt) без отрисовки: те же имена функций
 * (onFastest/onFullTest/onCheck/onRefreshAll/connectServer/…), те же правила списков (Живые/Ранее измеренные/Все),
 * та же цепочка автозапуска. Состояние меняется ТОЛЬКО на [ui] (как mutableStateOf в Compose); фоновая работа —
 * потоками, как в Kotlin. Окно перерисовывается по [changed].
 */
public sealed class MainScreenModel : IDisposable
{
    /// <summary>Свежесть подтверждения связи для «зелёного» (Kotlin HEALTH_FRESH_MS).</summary>
    public const long HEALTH_FRESH_MS = 330_000L;

    /// <summary>Число, если оно свежее (не старше [HEALTH_FRESH_MS]), иначе 0.</summary>
    public static double freshMbps(double? mbps, long atMs, long nowMs) =>
        mbps is > 0.0 && atMs > 0L && nowMs - atMs <= HEALTH_FRESH_MS ? mbps.Value : 0.0;

    private readonly Context context;
    private readonly IUiThread uiThread;
    private readonly Timer reloadTimer, ipTimer;
    private readonly ExitLocationDiscovery exitLocations;
    private ExitLocationDiscovery.Handle? exitLocationRun;
    private bool connectEarlyFromLocations;
    private bool earlyLocationConnected;
    private bool disposed;

    /// <summary>Автозапуск — один раз за процесс (Kotlin: top-level autoStartDone).</summary>
    private static bool autoStartDone;
    internal static void resetAutoStartForTest() => autoStartDone = false;

    public event Action? changed;

    /// <summary>
    /// Открыта ли вкладка «Главная» (в Kotlin её эффекты живут, только пока экран на месте): периодические перечитка
    /// реестра и подтверждение IP идут лишь тогда — на «Настройках» ipify через туннель каждые 12 с ни к чему.
    /// </summary>
    public volatile bool mainTabVisible = true;

    // ── состояние экрана (только на ui) ──
    private string subStatus = "";
    private List<ServerProfile> servers;
    private IReadOnlyList<SubSource> sources;
    private bool refreshingSubs;
    private volatile bool subRefreshCancel;
    private Dictionary<string, int> pingResults = new();
    private Dictionary<string, long> pingResultsAt = new();
    private Dictionary<string, double> speedResults = new();
    private Dictionary<string, bool> speedResultsFull = new();
    private Dictionary<string, long> speedResultsAt = new();
    private bool fullTesting;
    private FullTestRunner.Handle? fullHandle;
    private long fullTestGeneration;
    private bool checking;
    private long checkGeneration;
    private volatile bool checkCancel;
    private string checkStatus = "";
    private double? activeUploadMbps;
    private bool showCrashBanner;
    private string? lastServerKey;
    private bool lastRunning;
    private CancellationTokenSource? ipDelay;
    private string remeasureStatus = "";
    private string locationStatus = "";
    private bool remeasuring;
    private long testStartedMs;   // начало идущего полного теста: граница «Живых», пока он идёт
    private long liveFloorMs;     // то же для завершённого теста, см. LiveListPrefs
    private FirstAliveRace? quickRace;
    private const int QUICK_CANDIDATES = 24;
    private const int AUTO_START_CONFIRM_MS = 6_000;

    public MainScreenModel(Context context, IUiThread ui)
    {
        this.context = context;
        uiThread = ui;
        exitLocations = new ExitLocationDiscovery(context);
        servers = SubscriptionManager.allServers(context);
        sources = SubscriptionManager.sources(context);
        liveFloorMs = LiveListPrefs.floorMs(context);
        showCrashBanner = CrashReporter.hasUnseen();
        var p = ProxyState.state.value;
        lastRunning = p.running; lastServerKey = p.serverKey;

        // Перерисовка по внешним состояниям (collectAsState в Kotlin).
        ProxyState.state.changed += onProxyChanged;
        SettingsStore.state.changed += onAnyChanged;
        WinSettingsStore.state.changed += onAnyChanged;
        ExitLocationStore.state.changed += onAnyChanged;
        ExitLocationDiscovery.state.changed += onAnyChanged;
        BlocklistStore.state.changed += onAnyChanged;
        BlocklistStore.stopWordsSuspended.changed += onAnyChanged;
        TunnelHealth.state.changed += onHealthChanged;
        TunnelSpeed.state.changed += onAnyChanged;
        TunnelSpeed.measuring.changed += onAnyChanged;
        UpdateStore.record.changed += onAnyChanged;
        MonitorPrompt.state.changed += onAnyChanged;

        // Периодически перечитываем реестр (монитор пингует/мерит в фоне) — давности живые; не во время ручного теста.
        reloadTimer = new Timer(_ => this.ui(() => { if (mainTabVisible && !fullTesting && !checking) reloadServers(); }), null, 15_000, 15_000);
        // Пока прокси активен и окно на экране — подтверждаем связь ФАКТОМ каждые ~12 с (в фоне — монитор сам).
        ipTimer = new Timer(_ => post(() =>
        {
            if (UpdateFlowController.appInForeground && mainTabVisible && ProxyState.state.value.running && !checking) refreshIp();
        }), null, 12_000, 12_000);
    }

    public void Dispose()
    {
        disposed = true;
        exitLocations.cancel();
        ProxyState.state.changed -= onProxyChanged;
        SettingsStore.state.changed -= onAnyChanged;
        WinSettingsStore.state.changed -= onAnyChanged;
        ExitLocationStore.state.changed -= onAnyChanged;
        ExitLocationDiscovery.state.changed -= onAnyChanged;
        BlocklistStore.state.changed -= onAnyChanged;
        BlocklistStore.stopWordsSuspended.changed -= onAnyChanged;
        TunnelHealth.state.changed -= onHealthChanged;
        TunnelSpeed.state.changed -= onAnyChanged;
        TunnelSpeed.measuring.changed -= onAnyChanged;
        UpdateStore.record.changed -= onAnyChanged;
        MonitorPrompt.state.changed -= onAnyChanged;
        reloadTimer.Dispose(); ipTimer.Dispose();
        ipDelay?.Cancel();
    }

    private void post(Action a) { if (!disposed) uiThread.post(a); }
    private void ui(Action a) => post(() => { a(); notifyChanged(); });
    private bool fullCurrent(long generation) => Interlocked.Read(ref fullTestGeneration) == generation;
    private void fullUi(long generation, Action a) => ui(() => { if (fullCurrent(generation)) a(); });
    private bool checkCurrent(long generation) => Interlocked.Read(ref checkGeneration) == generation;
    private void checkUi(long generation, Action a) => ui(() => { if (checkCurrent(generation)) a(); });
    private void notifyChanged() { try { changed?.Invoke(); } catch (Exception e) { Log.w("MainScreenModel", "changed", e); } }
    private void onAnyChanged(object? _) => post(notifyChanged);
    private void onHealthChanged(object? _) => post(() =>
    {
        // Пр.134.C: отметить первый подтверждённый OK (предложение автозагрузки — позже).
        var proxy = ProxyState.state.value;
        if (proxy.running && TunnelHealth.isConfirmedFor(proxy.serverKey, JavaSystem.currentTimeMillis(), HEALTH_FRESH_MS))
            BootPrefs.markHealthyOnce(context);
        notifyChanged();
    });

    /// <summary>LaunchedEffect(proxy.running, proxy.serverKey) и LaunchedEffect(proxy.serverKey) Kotlin.</summary>
    private void onProxyChanged(object? _) => post(() =>
    {
        var proxy = ProxyState.state.value;
        var keyChanged = proxy.serverKey != lastServerKey;
        var runChanged = proxy.running != lastRunning;
        lastServerKey = proxy.serverKey; lastRunning = proxy.running;
        // Результат «Проверить» — про ПРЕЖНИЙ сервер → гасим при смене (кроме момента самой проверки).
        if (keyChanged && !checking) checkStatus = "";
        if (keyChanged || runChanged)
        {
            ipDelay?.Cancel();
            activeUploadMbps = null;   // Пр.123.B: сменился сервер/прокси встал — прежняя отдача не его
            if (proxy.running)
            {
                TunnelHealth.setPhase(TunnelHealth.Phase.VERIFYING, JavaSystem.currentTimeMillis(), "проверяю связь…");
                MonitorCoordinator.wake();   // немедленная проверка (не ждать цикла)
                var cts = ipDelay = new CancellationTokenSource();
                Task.Delay(800, cts.Token).ContinueWith(t => { if (!t.IsCanceled) post(refreshIp); }, TaskScheduler.Default);
            }
        }
        notifyChanged();
    });

    /// <summary>Возврат окна из трея/свёрнутого (resumeTick): сразу освежить IP — иначе плашка серела бы до ~12 с.</summary>
    public void onResume() => post(() =>
    {
        if (ProxyState.state.value.running && !checking) refreshIp();
        showCrashBanner = CrashReporter.hasUnseen();
        notifyChanged();
    });

    public void reloadServers() { servers = SubscriptionManager.allServers(context); CrashContext.registrySize = servers.Count; }

    /// <summary>
    /// Числа записаны в реестр, сессионные больше не нужны. Оставшись, они перекрывали бы свежие данные монитора до
    /// следующего теста: на Android их сбрасывал уход с экрана, здесь модель живёт, пока работает программа.
    /// </summary>
    private void clearSessionResults()
    {
        if (fullTesting) return;
        pingResults = new(); pingResultsAt = new(); speedResults = new(); speedResultsFull = new(); speedResultsAt = new();
    }
    public void reloadSources() => sources = SubscriptionManager.sources(context);

    /// <summary>Перечитать реестр и источники (после правок на вкладке «Подписки»).</summary>
    public void reloadAll() => ui(() => { reloadSources(); reloadServers(); });

    // ── эффективные значения (сессионное ?: сохранённое) ──
    private int? effPing(ServerProfile p) => effPing(p, ProxyState.state.value, TunnelSpeed.state.value);

    /// <summary>Снимок читает proxy/tunnelSpeed ОДИН раз и передаёт сюда — сортировка, «Живые» и плашка согласованы.</summary>
    private int? effPing(ServerProfile p, ProxyStatus proxy, TunnelSpeed.Speed ts)
    {
        var k = SubscriptionManager.serverKey(p);
        // АКТИВНЫЙ: живой пинг из TunnelSpeed приоритетнее сессионного (тот мог нести старый ✗ из полного теста).
        if (proxy.running && proxy.serverKey == k && ts.serverKey == k && ts.pingMs != null) return ts.pingMs;
        return pingResults.TryGetValue(k, out var v) ? v : p.pingMs;
    }
    private double? effSpeed(ServerProfile p) => speedResults.TryGetValue(SubscriptionManager.serverKey(p), out var v) ? v : p.speedMbps;
    private bool? effSpeedFull(ServerProfile p) => speedResultsFull.TryGetValue(SubscriptionManager.serverKey(p), out var v) ? v : p.speedFull;
    private long? effSpeedAt(ServerProfile p) =>
        speedResultsAt.TryGetValue(SubscriptionManager.serverKey(p), out var v) ? v : ServerFilter.speedMeasuredAtMs(p);
    private string effPingAge(ServerProfile p)
    {
        var key = SubscriptionManager.serverKey(p);
        if (pingResults.ContainsKey(key)) return speedAgeTextMs(pingResultsAt.TryGetValue(key, out var at) ? at : JavaSystem.currentTimeMillis());
        var age = speedAgeText(p.lastTestedTs);
        return age.Length > 0 ? age : p.pingMs != null ? "давно" : "";
    }
    // Как в ServerRow Kotlin: давность скорости — из СОХРАНЁННОЙ метки (speedTestedTs), не сессионной.
    private static string speedAge(ServerProfile p) => speedAgeText(p.speedTestedTs);
    // Пока идёт тест, в реестре ещё старая метка: новый замер показывал бы давность прошлого.
    private string effSpeedAge(ServerProfile p) =>
        speedResultsAt.TryGetValue(SubscriptionManager.serverKey(p), out var at) ? speedAgeTextMs(at) : speedAge(p);

    // Метки в реестре с точностью до минуты: граница «Живых» не должна быть точнее, иначе свежий замер окажется старше неё.
    private static long minuteFloor(long ms) => ms - ms % 60_000L;

    // ── действия ──
    private void startServer(ServerProfile p)
    {
        string cfg;
        try { cfg = XrayConfigBuilder.build(p); }
        catch (Exception e) { subStatus = $"ошибка конфига: {e.Message}"; return; }
        XrayProxyService.start(context, cfg, serverLabel(p, BlocklistStore.current()), SubscriptionManager.serverKey(p));
    }

    /// <summary>Смена фильтра не разрывает активный туннель, но отменяет устаревший подбор и полный тест.</summary>
    public void setLocation(string query) => ui(() => updateLocation(WinSettingsStore.current() with { locationQuery = query.Trim() }));

    public void setLocationMode(LocationMode mode) => ui(() => updateLocation(WinSettingsStore.current() with { locationMode = mode }));

    private void updateLocation(WinSettings next)
    {
        if (next == WinSettingsStore.current()) return;
        if (!WinSettingsStore.update(context, next))
        {
            locationStatus = "Не удалось записать win_settings.json. Локация не изменена.";
            return;
        }
        locationStatus = "";
        quickRace?.cancel();
        if (fullTesting) fullHandle?.cancel();
        MonitorCoordinator.wake();
    }

    /// <summary>Подключение с записью в журнал СМЕНЫ активного сервера (причина: ручной выбор/автозапуск).</summary>
    public void connectServer(ServerProfile p, string cause) => ui(() => connectServerNow(p, cause));

    private void connectServerNow(ServerProfile p, string cause)
    {
        var from = ServerLabels.displayForKey(context, ProxyState.state.value.serverKey);
        MonitorLog.@switch(context, from, displayName(p, BlocklistStore.current()), cause);
        startServer(p);
        MonitorCoordinator.wake();   // действие пользователя сбрасывает паузу монитора / прерывает перебор
    }

    /**
     * «Сначала связь» (ТЗ Elyor 2026-11-01): пока обновляются подписки, туннеля не было бы вовсе. Известные серверы —
     * последний, затем лучшие по прошлым замерам — проверяются сразу, первый живой становится активным.
     */
    private void connectFirstAlive(string cause)
    {
        if (!FirstAliveRace.tunnelNeeded()) return;
        var settings = SettingsStore.current();
        var bl = BlocklistStore.current();
        var curKey = ProxyState.state.value.serverKey;
        var lastKey = LastServerStore.load(context);
        var known = servers
            .Where(it => SubscriptionManager.serverKey(it) != curKey && (effPing(it) ?? 0) >= 0 && ServerFilter.locationAllowed(it) &&
                         !ServerFilter.isBlocked(it, bl) && !ServerFilter.isPaused(it, bl) && ServerFilter.protocolAllowed(it, settings))
            .DistinctBy(SubscriptionManager.serverKey)
            .OrderByDescending(it => SubscriptionManager.serverKey(it) == lastKey)
            .ThenByDescending(it => effSpeed(it) ?? 0.0)
            .ThenBy(it => effPing(it) ?? int.MaxValue)
            .Take(QUICK_CANDIDATES).ToList();
        if (known.Count == 0) return;
        quickRace?.cancel();
        var race = quickRace = new FirstAliveRace(context, p => ui(() =>
        {
            if (FirstAliveRace.tunnelNeeded()) connectServerNow(p, cause);
        }));
        foreach (var p in known) race.offer(p);
        race.complete();
    }

    public void onStop() => ui(() =>
    {
        quickRace?.cancel();
        var proxy = ProxyState.state.value;
        if (proxy.running)
            MonitorLog.@event(context, "switch", "Прокси остановлен", $"ручная остановка — {ServerLabels.displayForKey(context, proxy.serverKey) ?? proxy.label ?? "—"}");
        XrayProxyService.stop(context);
    });

    /// <summary>Внешний IP ЧЕРЕЗ активный SOCKS — реальная живость туннеля (не просто «сокет слушает»).</summary>
    public void refreshIp()
    {
        var owner = ProxyState.probeToken();
        if (owner == null) return;
        KThread.start(() =>
        {
            var ip = ExternalIpChecker.fetch(tunnel: owner);
            var nowMs = JavaSystem.currentTimeMillis();
            if (ip != null)
            {
                ProxyState.ifCurrent(owner, () => TunnelHealth.ok(ip, nowMs, owner.serverKey));
                if (WinSettingsStore.current().locationMode == LocationMode.IP && ExitLocationStore.countryCode(owner.serverKey) == null)
                {
                    var country = ExitLocationChecker.detect(new HttpRoute.Socks("127.0.0.1", XrayConfig.SOCKS_PORT));
                    var active = SubscriptionManager.allServers(context).FirstOrDefault(it => SubscriptionManager.serverKey(it) == owner.serverKey);
                    if (country != null && active != null)
                        ProxyState.ifCurrent(owner, () => ExitLocationStore.record(context, active, country.countryCode, country.source));
                }
            }
            else
                ProxyState.ifCurrent(owner, () =>
                {
                    if (TunnelHealth.snapshot().phase == TunnelHealth.Phase.OK)
                        TunnelHealth.setPhase(TunnelHealth.Phase.VERIFYING, nowMs, "связь не подтверждена — проверяю");
                });
            MonitorCoordinator.wake();
        }, "refresh-ip");
    }

    /// <summary>Обновить источники и параллельно определить неизвестные выходные страны на отдельных временных ядрах.</summary>
    public void onRefreshAll(Action? onComplete = null) => ui(() => onRefreshAllNow(onComplete));

    private void onRefreshAllNow(Action? onComplete, bool connectEarly = false)
    {
        if (refreshingSubs) return;
        var hasUrl = sources.Any(it => it.enabled && it.url.IsNotBlank());
        if (!hasUrl) { subStatus = "Нет включённых подписок для обновления"; return; }
        refreshingSubs = true; subRefreshCancel = false;
        connectEarlyFromLocations = connectEarly;
        earlyLocationConnected = false;
        ExitLocationDiscovery.Handle? discovery = null;
        discovery = exitLocations.run(WinSettingsStore.current().locationQuery, (p, _) => tryEarlyLocationConnect(p, discovery));
        exitLocationRun = discovery;
        discovery.offer(servers);
        CrashContext.set("обновление всех источников");
        TestProgress.startIndeterminate("Обновляю подписки…");
        KThread.start(() =>
        {
            var res = SubscriptionManager.refreshAllEnabled(context, cancelled: () => subRefreshCancel,
                onEach: (src, sum) => ui(() =>
                {
                    TestProgress.phase($"{src.name}: " + (sum.ok ? "обновлена" : "не удалось обновить"));
                    reloadSources();
                    if (sum.ok)
                    {
                        reloadServers();
                        discovery.offer(servers);
                    }
                }));
            var okN = res.Values.Count(it => it.ok); var failN = res.Values.Count(it => !it.ok);
            ui(() =>
            {
                reloadSources(); reloadServers();
                discovery.offer(servers);
                discovery.complete();
                refreshingSubs = false;
                TestProgress.finish(subRefreshCancel ? "Обновление прервано" : SubscriptionsModel.refreshedText(okN, failN));
                if (subRefreshCancel) { discovery.cancel(); return; }
                if (onComplete == null) return;
                if (!strictExitSelection()) { onComplete.Invoke(); return; }
                continueAfterExitLocations(discovery, onComplete);
            });
        }, "refresh-all");
    }

    private bool strictExitSelection()
    {
        var settings = WinSettingsStore.current();
        return settings.locationMode == LocationMode.IP && LocationFilter.countryCode(settings.locationQuery) != null;
    }

    private void continueAfterExitLocations(ExitLocationDiscovery.Handle discovery, Action onComplete) =>
        KThread.start(() =>
        {
            while (!discovery.wait(100) && strictExitSelection() && !subRefreshCancel) { }
            ui(() =>
            {
                if (ReferenceEquals(exitLocationRun, discovery) && !subRefreshCancel) onComplete();
            });
        }, "exit-location-wait");

    private void tryEarlyLocationConnect(ServerProfile profile, ExitLocationDiscovery.Handle? discovery) => ui(() =>
    {
        if (!connectEarlyFromLocations || earlyLocationConnected || !ReferenceEquals(exitLocationRun, discovery) ||
            !FirstAliveRace.tunnelNeeded() || !ServerFilter.locationAllowed(profile)) return;
        var blocklist = BlocklistStore.current();
        if (ServerFilter.isBlocked(profile, blocklist) || ServerFilter.isPaused(profile, blocklist) ||
            !ServerFilter.protocolAllowed(profile, SettingsStore.current())) return;
        earlyLocationConnected = true;
        connectServerNow(profile, "первый подтверждённый сервер выбранной страны");
    });

    /// <summary>Полный адаптивный тест; [serverList] != null → по заданному списку (перебор из «Проверить»).</summary>
    public void onFullTest(IReadOnlyList<ServerProfile>? serverList = null) => ui(() => onFullTestNow(serverList));

    private void onFullTestNow(IReadOnlyList<ServerProfile>? serverList)
    {
        if (fullTesting) return;
        // Пр.142: «Самый быстрый» БЕЗАКЦЕПТНО перебивает идущую проверку.
        if (checking)
        {
            Interlocked.Increment(ref checkGeneration);   // старый finally больше не владеет общими флагами
            checkCancel = true; ServerSpeedTester.abortCurrentMeasure(); checking = false; MonitorCoordinator.fullTestRunning = false;
        }
        checkStatus = "";
        IReadOnlyList<ServerProfile> all;
        if (serverList != null) all = serverList;
        else { servers = SubscriptionManager.allServers(context); all = servers; }
        if (all.Count == 0) { subStatus = "нет серверов"; return; }
        quickRace?.cancel();   // у теста своя гонка: две подключали бы друг друга по очереди
        var generation = Interlocked.Increment(ref fullTestGeneration);
        fullTesting = true;
        testStartedMs = minuteFloor(JavaSystem.currentTimeMillis());
        MonitorCoordinator.fullTestRunning = true;   // монитор молчит, пока идёт ручной тест
        // (Android: CPU-wakelock на время теста — на Windows не нужен, процесс не замораживают.)
        MonitorCoordinator.fullTestCancel = () => { if (fullCurrent(generation)) fullHandle?.cancel(); };
        MonitorCoordinator.wake();
        CrashContext.set("полный тест: старт");
        TestProgress.startIndeterminate("запуск…");
        pingResults = new(); pingResultsAt = new(); speedResults = new(); speedResultsFull = new(); speedResultsAt = new();

        fullHandle = FullTestRunner.run(
            context: context,
            allServers: all,
            onPhase: ph => fullUi(generation, () => { TestProgress.phase(ph); CrashContext.set($"тест: {ph}"); }),
            emitProgress: (done, total) => fullUi(generation, () => TestProgress.progress(done, total)),
            onPingResult: (p, ms) => fullUi(generation, () =>
            {
                var k = SubscriptionManager.serverKey(p);
                pingResults = new(pingResults) { [k] = ms }; pingResultsAt = new(pingResultsAt) { [k] = JavaSystem.currentTimeMillis() };
            }),
            onSpeedResult: (p, mbps, full) => fullUi(generation, () =>
            {
                var k = SubscriptionManager.serverKey(p);
                speedResults = new(speedResults) { [k] = mbps };
                speedResultsFull = new(speedResultsFull) { [k] = full };
                speedResultsAt = new(speedResultsAt) { [k] = JavaSystem.currentTimeMillis() };
            }),
            connect: p => fullUi(generation, () => startServer(p)),
            onDone: r => fullUi(generation, () =>
            {
                var pSnap = pingResults; var sSnap = speedResults; var sfSnap = speedResultsFull;   // снимок на ui
                KThread.start(() =>
                {
                    if (r.cancelled)
                    {
                        Thread.Sleep(1200);                    // дать прерванному замеру закрыть соединение
                        ServerSpeedTester.resetMeasureAbort(); // общий выход: монитор не остаётся «нем»
                    }
                    SubscriptionManager.applyPingResults(context, pSnap);
                    SubscriptionManager.applySpeedResultsTagged(context, sSnap.ToDictionary(kv => kv.Key, kv => (kv.Value, sfSnap.TryGetValue(kv.Key, out var f) ? f : true)));
                    ui(() =>
                    {
                        fullTesting = false; fullHandle = null;
                        MonitorCoordinator.fullTestRunning = false;
                        MonitorCoordinator.fullTestCancel = null; CrashContext.set("простой");
                        TestProgress.finish(r.cancelled ? "Отменено" : r.connected != null ? "Готово" : "Готово · рабочих серверов не нашлось");
                        reloadServers();
                        clearSessionResults();
                        Interlocked.Increment(ref fullTestGeneration);   // поздние ping/speed/phase этого прогона больше немы
                        if (!r.cancelled) { liveFloorMs = testStartedMs; LiveListPrefs.setFloorMs(context, liveFloorMs); }
                        // Активный — реальную скорость на плашку СРАЗУ (не ждём цикл монитора).
                        if (!r.cancelled && r.connected != null)
                            KThread.start(() =>
                            {
                                Thread.Sleep(1500);   // дать туннелю осесть после подключения
                                try { NetworkMonitor.probeActiveSpeedNow(context); } catch (Exception) { }
                            }, "probe-after-test");
                    });
                }, "full-test-persist");
            }));
    }

    /// <summary>«Самый быстрый» (Промпт 91.D): ПЕРЕД тестом обновить все включённые источники, затем полный тест.</summary>
    public void onFastest() => ui(onFastestNow);

    private void onFastestNow()
    {
        if (fullTesting || refreshingSubs) return;
        if (checking)
        {
            Interlocked.Increment(ref checkGeneration);
            checkCancel = true; ServerSpeedTester.abortCurrentMeasure(); checking = false; MonitorCoordinator.fullTestRunning = false; checkStatus = "";
        }
        var hasUrl = sources.Any(it => it.enabled && it.url.IsNotBlank());
        if (hasUrl) { connectFirstAlive("самый быстрый: первый живой"); onRefreshAllNow(onComplete: () => onFullTestNow(null), connectEarly: true); }
        else onFullTestNow(null);
    }

    /// <summary>Кнопка «Прервать»: на обновлении подписок — флаг, на тесте — отмена теста.</summary>
    public void onCancel() => ui(() =>
    {
        if (refreshingSubs) { subRefreshCancel = true; exitLocationRun?.cancel(); }
        else onCancelFullNow();
    });

    private void onCancelFullNow()
    {
        // Единый выход — onDone в onFullTestNow: там же снимаются флаги, сохраняются частичные результаты
        // и возвращаются замеры монитора. Здесь второй cleanup не нужен и раньше гонялся с onDone.
        fullHandle?.cancel();   // Пр.123.D: cancel() рвёт и ИДУЩИЙ замер
    }

    /// <summary>
    /// «Проверить» (трёхступенчатая лестница): пинг текущего → минимальный замер (порог 0.5) → полный (≥1 Мбит/с —
    /// держим) → иначе перебор последних живых (&lt;3 → «Самый быстрый», иначе полный тест по известным живым).
    /// </summary>
    public void onCheck() => ui(onCheckNow);

    private void onCheckNow()
    {
        if (checking) return;
        if (fullTesting || refreshingSubs) { checkStatus = "идёт другой тест — подождите"; return; }
        var curKey = ProxyState.state.value.serverKey;
        if (!ProxyState.state.value.running || curKey == null) { checkStatus = "Прокси не запущен — нажмите «Самый быстрый»"; return; }
        var generation = Interlocked.Increment(ref checkGeneration);
        checking = true; checkCancel = false; checkStatus = "Проверяю сервер…";
        ServerSpeedTester.resetMeasureAbort();
        MonitorCoordinator.fullTestRunning = true;   // монитор молчит, пока меряем активный
        string fmt(double v) => v < 0 ? "—" : r1(v);
        var cur = servers.FirstOrDefault(it => SubscriptionManager.serverKey(it) == curKey);
        KThread.start(() =>
        {
            var iterate = false;   // текущий мёртв/без трафика/медленный → в finally перебор последних живых
            try
            {
                if (!NetworkMonitor.directAlive()) { checkUi(generation, () => checkStatus = "Нет интернета — проверка невозможна"); return; }
                var pingMs = cur != null ? ServerTester.ping(context, cur) : -1L;
                if (!checkCurrent(generation) || checkCancel) { checkUi(generation, () => checkStatus = ""); return; }
                SubscriptionManager.applyPingResults(context, new Dictionary<string, int> { [curKey] = (int)pingMs });
                if (pingMs < 0)
                {
                    checkUi(generation, () => checkStatus = "Текущий сервер не отвечает — перебираю живые…");
                    iterate = true; return;
                }
                checkUi(generation, () => checkStatus = $"Сервер жив (пинг {pingMs} мс) — быстрый замер…");
                var minimal = ServerSpeedTester.measureActiveDownloadMinimal(context);
                if (!checkCurrent(generation) || checkCancel) { checkUi(generation, () => checkStatus = ""); return; }
                if (minimal < 0.5)
                {
                    checkUi(generation, () => checkStatus = $"Сервер жив (пинг {pingMs} мс), но трафик не идёт — перебираю живые…");
                    iterate = true; return;
                }
                checkUi(generation, () => checkStatus = $"Сервер жив (пинг {pingMs} мс, ~{fmt(minimal)}) — точный замер…");
                var down = ServerSpeedTester.measureActiveDownloadStaged(context);
                if (!checkCurrent(generation) || checkCancel) { checkUi(generation, () => checkStatus = ""); return; }
                var up = ServerSpeedTester.measureActiveUploadMbps(context);
                if (!checkCurrent(generation) || checkCancel) { checkUi(generation, () => checkStatus = ""); return; }
                if (down >= 1.0)
                {
                    SubscriptionManager.applySpeedResultsTagged(context, new Dictionary<string, (double, bool)> { [curKey] = (down, true) });
                    TunnelSpeed.setProbe(TunnelSpeed.snapshot().directDownMbps, down, up > 0 ? up : 0.0, JavaSystem.currentTimeMillis(), curKey);
                    TunnelHealth.ok(TunnelHealth.snapshot().ip, JavaSystem.currentTimeMillis(), curKey);
                    checkUi(generation, () =>
                    {
                        speedResults = new(speedResults) { [curKey] = down };
                        speedResultsFull = new(speedResultsFull) { [curKey] = true };
                        speedResultsAt = new(speedResultsAt) { [curKey] = JavaSystem.currentTimeMillis() };
                        activeUploadMbps = up > 0 ? up : null;
                        checkStatus = $"Соединение в норме: ↓{fmt(down)} / ↑{fmt(up)} Мбит/с (пинг {pingMs} мс)";
                    });
                }
                else
                {
                    SubscriptionManager.applySpeedResultsTagged(context, new Dictionary<string, (double, bool)> { [curKey] = (down, true) });
                    checkUi(generation, () => checkStatus = $"Текущий медленный (↓{fmt(down)} < 1 Мбит/с) — перебираю живые…");
                    iterate = true;
                }
            }
            catch (Exception e)
            {
                checkUi(generation, () => checkStatus = $"Ошибка проверки: {e.Message}");
            }
            finally
            {
                checkUi(generation, () =>
                {
                    checking = false; MonitorCoordinator.fullTestRunning = false; reloadServers(); clearSessionResults();
                    if (iterate && !checkCancel)
                    {
                        var bl = BlocklistStore.current();
                        var known = servers.Where(it =>
                        {
                            var k = SubscriptionManager.serverKey(it);
                            return k != curKey && effPing(it) is >= 0 && ServerFilter.locationAllowed(it) && !ServerFilter.isBlocked(it, bl) && !ServerFilter.isPaused(it, bl);
                        }).DistinctBy(SubscriptionManager.serverKey).ToList();
                        if (known.Count < 3) onFastestNow(); else onFullTestNow(known);
                    }
                });
            }
        }, "check");
    }

    /// <summary>Пр.101.B: отмена НЕМЕДЛЕННО — флаг + закрыть идущий замер.</summary>
    public void onCancelCheck() { checkCancel = true; ServerSpeedTester.abortCurrentMeasure(); }

    /// <summary>Промпт 91: «Не использовать» текущий сервер и сразу подобрать быстрейший (через полный тест).</summary>
    public void onRemoveCurrent() => ui(() =>
    {
        var proxy = ProxyState.state.value;
        var curKey = proxy.serverKey;
        if (curKey == null) return;
        var cur = servers.FirstOrDefault(it => SubscriptionManager.serverKey(it) == curKey);
        var name = cur != null ? displayName(cur, BlocklistStore.current()) : proxy.label ?? curKey;
        BlocklistStore.pauseServer(context, curKey, name, JavaSystem.currentTimeMillis());
        MonitorLog.@event(context, "switch", "Сервер исключён («Не использовать»)", name);
        onFullTestNow(null);
    });

    /// <summary>Промпт 91: «использовать ↔ не использовать» сервер (глаз в списках).</summary>
    public void toggleUse(ServerProfile p) => ui(() =>
    {
        var k = SubscriptionManager.serverKey(p);
        if (BlocklistStore.current().isPaused(k)) BlocklistStore.resumeServer(context, k);
        else BlocklistStore.pauseServer(context, k, displayName(p, BlocklistStore.current()), JavaSystem.currentTimeMillis());
    });

    /// <summary>Пр.147.B: нажатие на подсказку — включить протоколы, среди которых есть живые серверы.</summary>
    public void showHiddenProtocols() => ui(() =>
    {
        var s = SettingsStore.current();
        var snap = snapshot();
        if (snap.hiddenLiveProtocols.Count == 0) return;
        SettingsStore.update(context, s with { allowedProtocols = [.. s.allowedProtocols, .. snap.hiddenLiveProtocols] });
        MonitorCoordinator.wake();
    });

    public void dismissCrashBanner() => ui(() => { CrashReporter.markLatestSeen(); showCrashBanner = false; });

    public void dismissUpdateBanner() => ui(() => { UpdateStore.markDismissed(context); NotificationHelper.cancelUpdate(context); });

    public void toggleStopWordsSuspended() => ui(() =>
    {
        BlocklistStore.setStopWordsSuspended(!BlocklistStore.stopWordsSuspended.value);
        MonitorCoordinator.wake();
    });

    public void forceNormalMode() => KThread.start(() => WhiteListDetector.userForceNormal(context), "white-list-normal");

    /// <summary>Появилась сеть, пока окно открыто (Пр.136): повторить посев дефолтной подписки.</summary>
    public void onNetworkAvailable() => KThread.start(() => DefaultSeeder.maybeSeed(context, "network"), "seed-network");

    /**
     * Автозапуск при старте (по умолчанию, отключаемо). Один раз за процесс. 1) МГНОВЕННАЯ СВЯЗЬ — последний
     * успешный сервер (если в списке и проходит фильтры локации/стоп-листа/паузы); 2) ФОНОМ — посев/обновление подписок → полный тест.
     */
    public void autoStart() => ui(() =>
    {
        if (autoStartDone || !SettingsStore.current().autoStartOnLaunch) return;
        autoStartDone = true;
        if (!ProxyState.state.value.running)
        {
            var lastKey = LastServerStore.load(context);
            var last = lastKey == null ? null : servers.FirstOrDefault(it => SubscriptionManager.serverKey(it) == lastKey);
            var bl = BlocklistStore.current();
            if (last != null && ServerFilter.locationAllowed(last) && !ServerFilter.isBlocked(last, bl) && !ServerFilter.isPaused(last, bl))
                connectServerNow(last, "автозапуск (последний сервер)");
            else connectFirstAlive("автозапуск: первый живой");
        }
        // Последний сервер мог умереть: не ждём, пока обновятся подписки и дойдёт полный тест.
        KThread.start(() =>
        {
            Thread.Sleep(AUTO_START_CONFIRM_MS);
            ui(() => { if (!fullTesting) connectFirstAlive("автозапуск: первый живой"); });
        }, "auto-start-confirm");
        KThread.start(() =>
        {
            var justSeeded = SubscriptionManager.trySeedDefaultSource(context);
            var hasSubs = SubscriptionManager.sources(context).Any(it => it.enabled && it.url.IsNotBlank());
            ui(() =>
            {
                reloadSources(); reloadServers();
                if (justSeeded) onFullTestNow(null);
                else if (hasSubs) onRefreshAllNow(onComplete: () => onFullTestNow(null), connectEarly: true);
                else onFullTestNow(null);
            });
        }, "auto-start");
    });

    // ── «Нет живых серверов» (AppRoot Kotlin): предложение включить выключенные источники. Сами НЕ включаем. ──
    public void acceptEnablePrompt()
    {
        MonitorPrompt.clear(); NotificationHelper.cancelEnableSources(context);
        KThread.start(() =>
        {
            SubscriptionManager.enableAllDisabled(context);
            SubscriptionManager.refreshAllEnabled(context, cancelled: () => false, onEach: (_, _) => { });
            MonitorPrompt.resetDeclined();
            MonitorCoordinator.wake();   // продолжить перебор с начала
            ui(() => { reloadSources(); reloadServers(); });
        }, "enable-sources");
    }

    public void declineEnablePrompt() { MonitorPrompt.decline(); NotificationHelper.cancelEnableSources(context); }

    // ── детали сервера (ServerDetailDialog) и действия из него ──
    public ServerDetails details(ServerProfile p)
    {
        var bl = BlocklistStore.current();
        var k = SubscriptionManager.serverKey(p);
        var proxy = ProxyState.state.value;
        string v(string? x) => string.IsNullOrWhiteSpace(x) ? "—" : x;
        var rows = new List<(string, string)>();
        var custom = bl.customName(k) != null;
        if (custom) rows.Add(("Имя от сервера", providerName(p)));
        rows.Add(("Протокол", p.protocol.ToString()));
        rows.Add(("Адрес", $"{p.address}:{p.port}"));
        rows.Add(("Транспорт", p.network));
        rows.Add(("Безопасность", XGates.Core.Xray.Link.ServerProfileKt.normalizeStreamSecurity(p.security)));
        rows.Add(("SNI", v(p.sni)));
        rows.Add(("Fingerprint", v(p.fingerprint)));
        rows.Add(("Flow", v(p.flow)));
        var upload = proxy.running && proxy.serverKey == k ? activeUploadMbps : null;   // отдача — только у активного
        if (upload is > 0) rows.Add(("Отдача", $"{r1(upload.Value)} Мбит/с"));
        var paused = bl.isPaused(k);
        var blockedByKey = bl.isServerBlocked(k);
        return new ServerDetails(displayName(p, bl), rows, custom, blockedByKey,
            bl.matchesWord(providerName(p), bl.customName(k)), paused,
            paused ? "Отложен: не в «Живых» и автовыборе; вернётся в список." : "Отложить: убрать из «Живых» и автовыбора (виден в «Все серверы»).",
            blockedByKey ? "В стоп-листе: скрыт отовсюду; снять — здесь или Настройки → Стоп-лист." : "Стоп-лист: скрыть ОТОВСЮДУ (возврат через Настройки → Стоп-лист).");
    }

    public void toggleBlock(ServerProfile p) => ui(() =>
    {
        var bl = BlocklistStore.current(); var k = SubscriptionManager.serverKey(p);
        if (bl.isServerBlocked(k)) BlocklistStore.unblockServer(context, k);
        else BlocklistStore.blockServer(context, k, displayName(p, bl), JavaSystem.currentTimeMillis());
        remeasureStatus = "";
    });

    public void resetName(ServerProfile p) => ui(() => { BlocklistStore.clearName(context, SubscriptionManager.serverKey(p)); remeasureStatus = ""; });

    /// <summary>Сколько серверов с тем же ИСХОДНЫМ именем (опция «применить ко всем» в диалоге переименования).</summary>
    public int sameOriginalCount(ServerProfile p) { var o = providerName(p); return servers.Count(it => providerName(it) == o); }

    /// <summary>Переименовать (пустое имя = вернуть имя от сервера); [applyAll] — всем с тем же исходным именем.</summary>
    public void renameServer(ServerProfile p, string newName, bool applyAll) => ui(() =>
    {
        var original = providerName(p);
        var targets = applyAll ? servers.Where(it => providerName(it) == original).ToList() : [p];
        BlocklistStore.rename(context, targets.Select(it => (SubscriptionManager.serverKey(it), providerName(it))).ToList(), newName, JavaSystem.currentTimeMillis());
    });

    /// <summary>Отладка расхождения скорости: перемерить ОДИН сервер temp-инстансом, без параллели, с полным логом.</summary>
    public void onRemeasure(ServerProfile p) => ui(() =>
    {
        if (remeasuring) return;
        remeasuring = true;
        remeasureStatus = "меряю… (лог: тег ServerSpeedTester)";
        var key = SubscriptionManager.serverKey(p);
        KThread.start(() =>
        {
            var m = ServerSpeedTester.measureSpeedDetailed(context, p);
            SubscriptionManager.applySpeedResults(context, new Dictionary<string, double> { [key] = m.mbps });   // -1 при провале
            ui(() =>
            {
                speedResults = new(speedResults) { [key] = m.mbps };
                speedResultsAt = new(speedResultsAt) { [key] = JavaSystem.currentTimeMillis() };
                remeasureStatus = m.ok ? $"результат: {JavaNumbers.JavaDoubleToString(m.mbps)} Мбит/с" : $"НЕ ИЗМЕРЕНО — {m.reason}";
                remeasuring = false;
                reloadServers();
                clearSessionResults();
            });
        }, "remeasure");
    });

    public void clearRemeasureStatus() => ui(() => remeasureStatus = "");

    // ── снимок для отрисовки (тот же расчёт, что в теле BootScreen) ──
    private object?[] lastDumpKey = [];

    /// <summary>
    /// Приборы стоп-листа (Промпт 73.C): дамп фильтра на КАЖДОЕ реальное изменение его входов (как LaunchedEffect с
    /// ключами servers/blocklist/settings/pingResults/speedResults); гейт «Подробные логи» — внутри dump.
    /// </summary>
    private void dumpFilterIfChanged(AppSettings settings, Blocklist blocklist)
    {
        object?[] key = [servers, blocklist, settings, pingResults, speedResults];
        if (key.Length == lastDumpKey.Length && key.Zip(lastDumpKey).All(t => ReferenceEquals(t.First, t.Second))) return;
        lastDumpKey = key;
        try { BlocklistLog.dump(context, servers, settings, blocklist, effPing, effSpeed, cause: "recompose"); }
        catch (Exception e) { Log.w("MainScreenModel", "BlocklistLog.dump", e); }
    }

    public MainSnapshot snapshot()
    {
        var proxy = ProxyState.state.value;
        var settings = SettingsStore.current();
        var blocklist = BlocklistStore.current();
        var health = TunnelHealth.state.value;
        var tunnelSpeed = TunnelSpeed.state.value;
        var nowMs = JavaSystem.currentTimeMillis();

        dumpFilterIfChanged(settings, blocklist);
        var inLocation = servers.Where(ServerFilter.locationAllowed).ToList();
        var notBlocked = inLocation.Where(it => !ServerFilter.isBlocked(it, blocklist)).ToList();
        var allowedServers = notBlocked.Where(it => ServerFilter.protocolAllowed(it, settings)).ToList();
        var pausedShownCount = allowedServers.Count(it => ServerFilter.isPaused(it, blocklist));
        var hiddenCount = servers.Count - allowedServers.Count + pausedShownCount;
        var hiddenLiveByProto = notBlocked
            .Where(it => !ServerFilter.isPaused(it, blocklist))
            .Where(it => !ServerFilter.protocolAllowed(it, settings))
            .Where(it => (effPing(it, proxy, tunnelSpeed) ?? -1) >= 0)
            .ToList();
        var hiddenLiveProtocols = hiddenLiveByProto.Select(it => it.protocol).Distinct().ToList();

        // ТОП по РЕАЛЬНОЙ скорости: измеренные выше непомеренных; среди измеренных — по скорости убыв.; без замера — по пингу.
        var shown = allowedServers.OrderBy(it => it, Comparer<ServerProfile>.Create((a, b) =>
        {
            var sa = effSpeed(a) ?? 0.0; var sb = effSpeed(b) ?? 0.0;
            bool hasA = sa > 0.0, hasB = sb > 0.0;
            if (hasA && hasB) return sb.CompareTo(sa);
            if (hasA != hasB) return hasA ? -1 : 1;
            return (effPing(a, proxy, tunnelSpeed) ?? int.MaxValue).CompareTo(effPing(b, proxy, tunnelSpeed) ?? int.MaxValue);
        })).ToList();   // OrderBy стабилен — как sortedWith

        var activeServer = servers.FirstOrDefault(it => proxy.running && proxy.serverKey != null && SubscriptionManager.serverKey(it) == proxy.serverKey);
        var discriminators = buildDiscriminators(servers, blocklist);

        // ТЗ Elyor 2026-11-01: «Живые» — только найденное последним тестом; пока он идёт, список растёт по мере находок.
        var freshFloor = fullTesting ? testStartedMs : liveFloorMs;
        ServerFilter.Tier tierOf(ServerProfile p) => ServerFilter.tier(p, effPing(p, proxy, tunnelSpeed), effSpeed(p), effSpeedAt(p), nowMs, settings, blocklist, freshFloor);
        var activeProven = proxy.running && health.lastOkMs > 0 && health.serverKey == proxy.serverKey &&
            health.phase != TunnelHealth.Phase.RECOVERING && health.phase != TunnelHealth.Phase.NO_SERVERS;
        bool isProvenActive(ServerProfile p) => activeProven && proxy.serverKey == SubscriptionManager.serverKey(p);
        var alive = shown.Where(p => tierOf(p) == ServerFilter.Tier.LIVE || isProvenActive(p)).ToList();
        var prevMeasured = shown.Where(p => tierOf(p) == ServerFilter.Tier.PREVIOUS && !isProvenActive(p)).ToList();

        ServerRowInfo row(ServerProfile p, int number, bool canBeActive = true)
        {
            var k = SubscriptionManager.serverKey(p);
            return new ServerRowInfo(p, k, displayName(p, blocklist), canBeActive && proxy.running && proxy.serverKey == k, number,
                effSpeed(p), effSpeedFull(p), effSpeedAge(p), effPing(p, proxy, tunnelSpeed), effPingAge(p),
                discriminators.TryGetValue(k, out var c) ? c : "", ServerFilter.isPaused(p, blocklist));
        }

        var activeHidden = activeServer != null && !ServerFilter.protocolAllowed(activeServer, settings);
        var activeLocationHidden = activeServer != null && !ServerFilter.locationAllowed(activeServer);
        var activeBlocked = activeServer != null && ServerFilter.isBlocked(activeServer, blocklist);
        var healthLine =
            !proxy.running ? "" :
            health.phase == TunnelHealth.Phase.OK ? "" :
            health.phase == TunnelHealth.Phase.NO_INTERNET ? "Нет интернета" :
            health.phase == TunnelHealth.Phase.RECOVERING
                ? (health.lastOkMs > 0 ? $"Связь с сервером прервалась {humanAgo(nowMs - health.lastOkMs)} назад" : "Связь с сервером ещё не установлена")
                  + " · " + health.detail.IfBlank("подключаюсь к живому серверу") :
            health.phase == TunnelHealth.Phase.NO_SERVERS
                ? "Рабочих серверов нет" + (health.lastCheckMs > 0 ? $" · последняя попытка {monitorTime(health.lastCheckMs)}" : "") :
            "Проверяю связь…";
        var ipVerified = proxy.running && TunnelHealth.isConfirmedFor(proxy.serverKey, nowMs, HEALTH_FRESH_MS);
        var ipForActive = health.serverKey == proxy.serverKey ? health.ip : "";
        var ts = tunnelSpeed.serverKey == proxy.serverKey ? tunnelSpeed : new TunnelSpeed.Speed();
        var liveTunnelFresh = freshMbps(ts.tunnelDownMbps, ts.measuredAtMs, nowMs) > 0.0 || freshMbps(ts.flowDownMbps, ts.flowAtMs, nowMs) > 0.0;
        var connConfirmed = ipVerified || liveTunnelFresh;
        var status = new StatusInfo(
            running: proxy.running, verified: connConfirmed, ipText: ipForActive, statusLine: healthLine,
            serverName: activeServer != null ? displayName(activeServer, blocklist) : proxy.label,
            serverNumber: alive.FindIndex(it => proxy.running && proxy.serverKey == SubscriptionManager.serverKey(it)) + 1,
            subtitle: activeServer != null ? protoNetSec(activeServer) : null,
            speedMbps: activeServer != null ? effSpeed(activeServer) : null,
            pingMs: activeServer != null ? effPing(activeServer, proxy, tunnelSpeed) : null,
            pingAge: tunnelSpeed.serverKey == proxy.serverKey && tunnelSpeed.pingAtMs > 0L ? speedAgeTextMs(tunnelSpeed.pingAtMs) : "",
            uploadMbps: activeUploadMbps,
            directDownMbps: ts.directDownMbps, tunnelDownMbps: ts.tunnelDownMbps, tunnelUpMbps: ts.tunnelUpMbps,
            flowDownMbps: ts.flowDownMbps, flowUpMbps: ts.flowUpMbps, flowAtMs: ts.flowAtMs,
            liveMeasuredAtMs: ts.measuredAtMs, speedMeasuring: TunnelSpeed.measuring.value, tunnelOk: connConfirmed, hidden: activeHidden,
            locationHidden: activeLocationHidden, blocked: activeBlocked,
            problem: proxy.running && health.phase is TunnelHealth.Phase.NO_INTERNET or TunnelHealth.Phase.RECOVERING or TunnelHealth.Phase.NO_SERVERS,
            message: proxy.message, paused: proxy.paused);

        var save = settings.trafficSaveMode;
        var reason = !settings.economyEnabled ? "выкл" : !settings.trafficSaveAutoByNetwork ? "всегда" : save ? "моб. сеть" : "Wi-Fi";

        return new MainSnapshot(
            status: status,
            alive: alive.Select((p, i) => row(p, i + 1)).ToList(),
            prevMeasured: prevMeasured.Select(p => row(p, 0, canBeActive: false)).ToList(),   // Kotlin: isActive = false
            all: shown.Select(p => row(p, 0)).ToList(),
            hiddenCount: hiddenCount,
            locationQuery: WinSettingsStore.current().locationQuery.Trim(),
            locationMode: WinSettingsStore.current().locationMode,
            locationPendingCount: ExitLocationDiscovery.state.value.running ? ExitLocationDiscovery.state.value.pending : 0,
            availableLocations: WinSettingsStore.current().locationMode == LocationMode.IP
                ? LocationFilter.availableLocations(servers)
                : LocationFilter.declaredLocations(servers),
            locationMatchCount: inLocation.Count,
            locationStatus: locationStatus,
            noProtocolsAllowed: settings.allowedProtocols.Count == 0 && servers.Count > 0,
            hiddenLiveProtocols: hiddenLiveByProto.Count > 0 && alive.Count < 3 ? hiddenLiveProtocols : [],
            hiddenLiveHint: hiddenLiveByProto.Count > 0 && alive.Count < 3
                ? $"Есть живые серверы, скрытые фильтром протоколов ({string.Join(", ", hiddenLiveProtocols)}): {hiddenLiveByProto.Count}. Нажмите, чтобы показать их."
                : "",
            serversEmpty: servers.Count == 0,
            sourcesEmpty: sources.Count == 0,
            fullTesting: fullTesting, refreshingSubs: refreshingSubs,
            checking: checking, checkStatus: checkStatus, subStatus: subStatus,
            showCrashBanner: showCrashBanner,
            updateBanner: UpdateStore.bannerVersion(settings.notifyNewVersions),
            whiteListModeActive: settings.whiteListModeActive,
            stopWordsSuspended: BlocklistStore.stopWordsSuspended.value,
            modeLine: $"Режим: {(save ? "экономия" : "обычный")} · {reason} ›",
            enablePrompt: MonitorPrompt.state.value,
            remeasureStatus: remeasureStatus,
            remeasuring: remeasuring);
    }
}
