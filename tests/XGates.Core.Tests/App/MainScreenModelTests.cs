using XGates.App;
using XGates.Core.Monitor;
using XGates.Core.Platform;
using XGates.Core.Service;
using XGates.Core.Settings;
using XGates.Core.Subscription;
using XGates.Core.Tests.Libv2ray;
using XGates.Core.Xray;
using XGates.Core.Xray.Link;

namespace XGates.Core.Tests.App;

/// <summary>
/// «Главная» (порт BootScreen) на НАСТОЯЩЕМ xray, герметично: «Самый быстрый» без подписок с URL = сразу полный тест →
/// подключение живого, мёртвый отсеян; списки «Живые/Все» и плашка; «Проверить» без прокси и с прокси (лестница до
/// «Соединение в норме»); «Не использовать» исключает сервер и переподбирает; глаз «использовать ↔ нет»; автозапуск
/// поднимает последний сервер сразу и запускает тест. Порты прокси — свободные (не 10815, чтобы не мешать машине).
/// </summary>
[Collection("xray")]
public sealed class MainScreenModelTests : IDisposable
{
    private readonly LocalTestNet net = new();
    private readonly Context ctx = new(Path.Combine(Path.GetTempPath(), "xgates-main-" + Guid.NewGuid().ToString("N")));
    private readonly SerialUiThread ui = new();
    private MainScreenModel? model;
    private readonly IReadOnlyList<string> savedFallbacks = ServerSpeedTester.uploadFallbacks;

    public MainScreenModelTests()
    {
        ServerSpeedTester.probesOverrideForTest = [$"http://127.0.0.1:{net.HttpPort}/bytes?n=30000000&slow=1"];
        // Герметично: замеры монитора и «Проверить» (прямой канал, отдача) — только на локальный стенд.
        ServerSpeedTester.uploadFallbacks = [];
        SettingsStore.update(ctx, SettingsStore.current() with
        {
            directProbeUrl = $"http://127.0.0.1:{net.HttpPort}/bytes?n=30000000&slow=1",
            uploadProbeUrl = $"http://127.0.0.1:{net.HttpPort}/up?slow=1",
        });
        NetworkMonitor.directAliveOverrideForTest = () => true;
        ExternalIpChecker.onceOverrideForTest = _ => "198.51.100.1";
        ExitLocationStore.resetForTest();
        ExitLocationChecker.checkOverrideForTest = null;
        WinSettingsStore.update(ctx, new WinSettings { socksPort = LocalTestNet.FreePort(), httpPort = LocalTestNet.FreePort() });
        SubscriptionManager.init(ctx);
        LastServerStore.save(ctx, null);
        MainScreenModel.resetAutoStartForTest();
        TestProgress.clear();
    }

    public void Dispose()
    {
        model?.Dispose();
        XrayProxyService.shutdown();
        ui.Dispose();
        ExitLocationChecker.checkOverrideForTest = null;
        ExitLocationStore.resetForTest();
        WinSettingsStore.resetForTest();
        ServerSpeedTester.probesOverrideForTest = null;
        ServerSpeedTester.uploadFallbacks = savedFallbacks;
        SettingsStore.update(ctx, SettingsStore.current() with
        {
            directProbeUrl = SettingsStore.DEFAULTS.directProbeUrl,
            uploadProbeUrl = SettingsStore.DEFAULTS.uploadProbeUrl,
        });
        NetworkMonitor.directAliveOverrideForTest = null;
        ExternalIpChecker.onceOverrideForTest = null;
        net.Dispose();
        try { Directory.Delete(ctx.filesDir, true); } catch (IOException) { }
    }

    private static bool WaitUntil(Func<bool> cond, int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { if (cond()) return true; Thread.Sleep(100); }
        return cond();
    }

    private MainSnapshot Snap() { ui.drain(); MainSnapshot? s = null; using var e = new ManualResetEventSlim(); ui.post(() => { s = model!.snapshot(); e.Set(); }); e.Wait(10_000); return s!; }

    private void Import(params int[] ports) => ImportNamed(ports.Select((p, i) => (p, $"srv{i}")).ToArray());

    private void ImportNamed(params (int port, string name)[] entries)
    {
        var body = string.Join("\n", entries.Select(it =>
            $"vless://{LocalTestNet.Uuid}@127.0.0.1:{it.port}?type=tcp&security=none#{Uri.EscapeDataString(it.name)}"));
        var (_, r) = SubscriptionManager.addLocalFromBody(ctx, body, "local");
        Assert.True(r.ok, r.error);
        model = new MainScreenModel(ctx, ui);
    }

    private ServerProfile ImportWithHoles()
    {
        var port = net.StartVlessServer();
        var good = $"vless://{LocalTestNet.Uuid}@127.0.0.1:{port}?type=tcp&security=none#good";
        var holes = Enumerable.Range(1, 96).Select(i => $"vless://{LocalTestNet.Uuid}@10.255.255.{i}:443?type=tcp&security=none#hole{i}");
        var (_, imported) = SubscriptionManager.addLocalFromBody(ctx, string.Join("\n", holes.Prepend(good)), "local");
        Assert.True(imported.ok, imported.error);
        model = new MainScreenModel(ctx, ui);
        return SubscriptionManager.allServers(ctx).Single(it => it.address == "127.0.0.1");
    }

    private bool WaitTestDone(int ms = 120_000) => WaitUntil(() => { var s = Snap(); return !s.fullTesting && !s.refreshingSubs && !TestProgress.state.value.active; }, ms);

    [Fact]
    public void Fastest_without_url_sources_runs_full_test_connects_alive_and_lists_it()
    {
        int dead = LocalTestNet.FreePort(), a = net.StartVlessServer(), b = net.StartVlessServer();
        Import(dead, a, b);
        var before = Snap();
        Assert.True(before.status.running == false && before.all.Count == 3 && before.alive.Count == 0);

        model!.onFastest();
        Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "тест не стартовал");
        Assert.True(WaitTestDone(), "тест не завершился: " + TestProgress.state.value.phase);
        Assert.True(WaitUntil(() => ProxyState.state.value.running, 10_000), ProxyState.state.value.message);
        Assert.Equal("Готово", TestProgress.state.value.phase);

        // Связь подтверждена фактом → активный в «Живых» с номером, плашка называет его же.
        Assert.True(WaitUntil(() => { MonitorCoordinator.wake(); return Snap().status.verified; }, 30_000), "связь не подтверждена");
        var s = Snap();
        var active = Assert.Single(s.all, r => r.isActive);
        Assert.NotEqual("srv0", active.name);   // srv0 — мёртвый порт
        Assert.Contains(s.alive, r => r.isActive && r.number > 0);
        Assert.Equal(active.name, s.status.serverName);
        Assert.True(s.status.serverNumber > 0);
        Assert.Equal("198.51.100.1", s.status.ipText);
        Assert.Equal("VLESS · tcp · none", s.status.subtitle);   // enum как в Kotlin (toString = имя)
        Assert.DoesNotContain(s.alive, r => r.name == "srv0");
        var deadRow = Assert.Single(s.all, r => r.name == "srv0");
        Assert.Equal(-1, deadRow.pingMs);       // пинг ✗ сохранён в реестр
    }

    [Fact]
    public void Location_filter_limits_fastest_and_keeps_active_outside_selection_connected()
    {
        int de = net.StartVlessServer(), nl = net.StartVlessServer();
        ImportNamed((de, "🇩🇪 Германия · Frankfurt"), (nl, "🇳🇱 Нидерланды · Amsterdam"));
        var initial = Snap();
        Assert.Equal(2, initial.locationMatchCount);
        Assert.Equal(["Германия", "Нидерланды"], initial.availableLocations);

        model!.setLocation("  Германия  ");
        var filtered = Snap();
        Assert.Equal("Германия", filtered.locationQuery);
        Assert.Equal(1, filtered.locationMatchCount);
        Assert.Contains("Frankfurt", Assert.Single(filtered.all).name);
        Assert.Equal(1, filtered.hiddenCount);

        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        var (savedQuick, savedExact) = (FullTestRunner.measureQuick, FullTestRunner.measureExact);
        FullTestRunner.measureQuick = (_, p) => { measured.Add(p.remarks); return 5.0; };
        FullTestRunner.measureExact = (_, p) => { measured.Add(p.remarks); return 5.0; };
        try
        {
            model.onFastest();
            Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "тест не стартовал");
            Assert.True(WaitTestDone(), "тест не завершился: " + TestProgress.state.value.phase);
            var deKey = SubscriptionManager.serverKey(SubscriptionManager.allServers(ctx).Single(p => p.remarks.Contains("Frankfurt")));
            Assert.True(WaitUntil(() => ProxyState.state.value is { running: true } p && p.serverKey == deKey, 10_000), ProxyState.state.value.message);
            Assert.Contains(measured, name => name.Contains("Frankfurt"));
            Assert.DoesNotContain(measured, name => name.Contains("Amsterdam"));
            Assert.Null(SubscriptionManager.allServers(ctx).Single(p => p.remarks.Contains("Amsterdam")).pingMs);
            Assert.False(Snap().status.locationHidden);

            model.setLocation("Нидерланды");
            var outside = Snap();
            Assert.True(outside.status.locationHidden);
            Assert.Contains("Amsterdam", Assert.Single(outside.all).name);
            Assert.Equal(deKey, ProxyState.state.value.serverKey);
            Assert.True(ProxyState.state.value.running);
        }
        finally { (FullTestRunner.measureQuick, FullTestRunner.measureExact) = (savedQuick, savedExact); }
    }

    [Fact]
    public void Cancel_full_test_finishes_through_common_done_path()
    {
        var holes = Enumerable.Range(1, 96).Select(i => $"vless://{LocalTestNet.Uuid}@10.255.255.{i}:443?type=tcp&security=none#hole{i}");
        var (_, imported) = SubscriptionManager.addLocalFromBody(ctx, string.Join("\n", holes), "holes");
        Assert.True(imported.ok, imported.error);
        model = new MainScreenModel(ctx, ui);

        model.onFullTest();
        Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "тест не стартовал");
        model.onCancel();

        Assert.True(WaitTestDone(10_000), "общий onDone не завершил отмену: " + TestProgress.state.value.phase);
        Assert.Equal("Отменено", TestProgress.state.value.phase);
        Assert.False(MonitorCoordinator.fullTestRunning);
        Assert.Null(MonitorCoordinator.fullTestCancel);
    }

    [Fact]
    public void Cancelled_full_test_cannot_overlap_replacement()
    {
        var p = ImportWithHoles();
        XrayProxyService.start(ctx, XrayConfigBuilder.build(p), ServerLabels.full(p), "missing-from-registry");
        Assert.True(WaitUntil(() => ProxyState.state.value.running, 10_000), ProxyState.state.value.message);
        TunnelHealth.ok("198.51.100.1", JavaSystem.currentTimeMillis(), "missing-from-registry");   // без FirstAliveRace
        // Здесь проверяются поколения операций, а не throughput: приоритетный замер не должен ждать медленный стенд.
        var immediateProbe = $"http://127.0.0.1:{net.HttpPort}/generate_204";
        ServerSpeedTester.probesOverrideForTest = [immediateProbe];
        SettingsStore.update(ctx, SettingsStore.current() with { directProbeUrl = immediateProbe });

        var (savedQuick, savedExact) = (FullTestRunner.measureQuick, FullTestRunner.measureExact);
        var calls = 0;
        using var firstMeasure = new ManualResetEventSlim();
        using var secondMeasure = new ManualResetEventSlim();
        using var firstRelease = new ManualResetEventSlim();
        using var secondRelease = new ManualResetEventSlim();
        FullTestRunner.measureQuick = (_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1) { firstMeasure.Set(); firstRelease.Wait(30_000); }
            else { secondMeasure.Set(); secondRelease.Wait(30_000); }
            return 1.0;
        };
        FullTestRunner.measureExact = (_, _) => 1.0;
        try
        {
            model!.onFullTest();
            Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "тест не стартовал");
            Assert.True(firstMeasure.Wait(15_000), "первый тест не дошёл до замера: " + TestProgress.state.value.phase);
            model.onCancel();
            model.onFullTest();   // старый onDone ещё сохраняет результаты: новый пока не должен начаться
            Assert.False(secondMeasure.Wait(15_000), "новый тест дошёл до замера до завершения отменённого");

            firstRelease.Set();
            Assert.True(WaitTestDone(15_000), "отменённый тест не завершил общий хвост");
            model.onFullTest();
            Assert.True(secondMeasure.Wait(15_000), "после завершения отмены новый тест не стартовал");
            secondRelease.Set();
            Assert.True(WaitTestDone(30_000), "новый тест не завершился");
        }
        finally
        {
            firstRelease.Set(); secondRelease.Set();
            (FullTestRunner.measureQuick, FullTestRunner.measureExact) = (savedQuick, savedExact);
        }
    }

    [Fact]
    public void Interrupted_check_cannot_clear_new_full_test_state()
    {
        var p = ImportWithHoles();
        XrayProxyService.start(ctx, XrayConfigBuilder.build(p), ServerLabels.full(p), "missing-from-registry");
        Assert.True(WaitUntil(() => ProxyState.state.value.running, 10_000), ProxyState.state.value.message);
        TunnelHealth.ok("198.51.100.1", JavaSystem.currentTimeMillis(), "missing-from-registry");   // без FirstAliveRace
        // Здесь проверяются поколения операций, а не throughput: приоритетный замер не должен ждать медленный стенд.
        var immediateProbe = $"http://127.0.0.1:{net.HttpPort}/generate_204";
        ServerSpeedTester.probesOverrideForTest = [immediateProbe];
        SettingsStore.update(ctx, SettingsStore.current() with { directProbeUrl = immediateProbe });

        var (savedQuick, savedExact) = (FullTestRunner.measureQuick, FullTestRunner.measureExact);
        using var checkEntered = new ManualResetEventSlim();
        using var checkRelease = new ManualResetEventSlim();
        using var fullMeasure = new ManualResetEventSlim();
        using var fullRelease = new ManualResetEventSlim();
        NetworkMonitor.directAliveOverrideForTest = () => { checkEntered.Set(); checkRelease.Wait(30_000); return true; };
        FullTestRunner.measureQuick = (_, _) => { fullMeasure.Set(); fullRelease.Wait(30_000); return 1.0; };
        FullTestRunner.measureExact = (_, _) => 1.0;
        try
        {
            model!.onCheck();
            Assert.True(checkEntered.Wait(10_000), "проверка не дошла до блокирующей пробы");
            model.onFastest();
            Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "полный тест не начался");
            Assert.True(fullMeasure.Wait(15_000), "полный тест не стартовал: " + TestProgress.state.value.phase);

            checkRelease.Set();
            Thread.Sleep(500);   // curKey отсутствует в реестре: старому finally нечего больше ждать
            Assert.True(Snap().fullTesting);
            Assert.True(MonitorCoordinator.fullTestRunning, "старый finally снял флаг нового полного теста");

            fullRelease.Set();
            Assert.True(WaitTestDone(30_000), "полный тест не завершился");
        }
        finally
        {
            checkRelease.Set(); fullRelease.Set();
            NetworkMonitor.directAliveOverrideForTest = () => true;
            (FullTestRunner.measureQuick, FullTestRunner.measureExact) = (savedQuick, savedExact);
        }
    }

    [Fact]
    public void Live_list_shows_only_what_the_test_found_and_stale_ones_move_to_previous()
    {
        int a = net.StartVlessServer(), b = net.StartVlessServer();
        Import(a, b);
        // srv1 живой, в реестре свежий замер, но этот тест его не проверяет: в «Живых» ему не место.
        var servers = SubscriptionManager.allServers(ctx);
        var tested = servers.First(it => it.remarks == "srv0");
        var skipped = SubscriptionManager.serverKey(servers.First(it => it.remarks == "srv1"));
        SubscriptionManager.applyPingResults(ctx, new Dictionary<string, int> { [skipped] = 50 });
        SubscriptionManager.applySpeedResults(ctx, new Dictionary<string, double> { [skipped] = 99.0 });
        model!.reloadAll();
        Assert.True(WaitUntil(() => Snap().alive.Any(r => r.key == skipped), 5_000), "до теста запись из реестра в «Живых»");

        // Метки в реестре с точностью до минуты: тест должен начаться в следующей.
        Thread.Sleep(TimeSpan.FromSeconds(61 - DateTime.Now.Second));
        model!.onFullTest([tested]);
        Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "тест не стартовал");
        Assert.DoesNotContain(Snap().alive, r => r.key == skipped);
        Assert.True(WaitTestDone(), "тест не завершился: " + TestProgress.state.value.phase);
        Assert.True(WaitUntil(() => ProxyState.state.value.running, 10_000), ProxyState.state.value.message);

        var after = Snap();
        Assert.Contains(after.alive, r => r.name == "srv0");
        Assert.DoesNotContain(after.alive, r => r.key == skipped);
        Assert.Contains(after.prevMeasured, r => r.key == skipped);
    }

    [Fact]
    public void After_test_monitor_data_is_not_shadowed_by_session_results()
    {
        int a = net.StartVlessServer(), b = net.StartVlessServer();
        Import(a, b);
        model!.onFastest();
        Assert.True(WaitUntil(() => Snap().fullTesting, 5_000), "тест не стартовал");
        Assert.True(WaitTestDone(), "тест не завершился: " + TestProgress.state.value.phase);
        Assert.True(WaitUntil(() => ProxyState.state.value.running, 10_000), ProxyState.state.value.message);

        // Монитор записал в реестр: второй сервер перестал отвечать.
        var other = SubscriptionManager.allServers(ctx).First(it => SubscriptionManager.serverKey(it) != ProxyState.state.value.serverKey);
        SubscriptionManager.applyPingResults(ctx, new Dictionary<string, int> { [SubscriptionManager.serverKey(other)] = -1 });
        model!.reloadAll();
        Assert.True(WaitUntil(() => Snap().alive.All(r => r.key != SubscriptionManager.serverKey(other)), 5_000),
            "сессионный пинг теста перекрыл свежий из реестра");
    }

    [Fact]
    public void Check_without_proxy_says_so_and_with_proxy_confirms_connection()
    {
        Import(net.StartVlessServer());
        model!.onCheck();
        Assert.True(WaitUntil(() => Snap().checkStatus == "Прокси не запущен — нажмите «Самый быстрый»", 5_000), Snap().checkStatus);

        var p = SubscriptionManager.allServers(ctx)[0];
        model.connectServer(p, "ручной выбор");
        Assert.True(WaitUntil(() => ProxyState.state.value.running, 10_000), ProxyState.state.value.message);
        Assert.Contains(MonitorLog.state.value, e => e.text.Contains("ручной выбор") || e.detail.Contains("ручной выбор"));

        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var savedSink = Log.Sink;
        Log.Sink = new CaptureSink(logs);
        model.onCheck();
        var done = WaitUntil(() => { var s = Snap(); return !s.checking && s.checkStatus.Length > 0 && !s.checkStatus.StartsWith("Проверяю") && !s.checkStatus.StartsWith("Сервер жив"); }, 60_000);
        Log.Sink = savedSink;
        Assert.True(done, Snap().checkStatus + "\n" + string.Join("\n", logs.TakeLast(40)));
        var st = Snap();
        Assert.StartsWith("Соединение в норме: ↓", st.checkStatus);
        Assert.Contains("Мбит/с (пинг ", st.checkStatus);
        Assert.True(st.status.verified);
        Assert.NotNull(st.status.speedMbps);

        // Смена активного сервера гасит результат «Проверить» (он про прежний сервер).
        model.onStop();
        Assert.True(WaitUntil(() => !ProxyState.state.value.running, 10_000));
        Assert.True(WaitUntil(() => Snap().checkStatus == "", 5_000), Snap().checkStatus);
        Assert.False(Snap().status.running);
    }

    [Fact]
    public void Exclude_current_pauses_it_and_reselects_and_eye_toggle_resumes()
    {
        int a = net.StartVlessServer(), b = net.StartVlessServer();
        Import(a, b);
        var servers = SubscriptionManager.allServers(ctx);
        model!.connectServer(servers[0], "ручной выбор");
        Assert.True(WaitUntil(() => ProxyState.state.value.running && ProxyState.state.value.serverKey == SubscriptionManager.serverKey(servers[0]), 10_000));

        model.onRemoveCurrent();   // «Не использовать»: на паузу + полный тест
        Assert.True(WaitUntil(() => BlocklistStore.current().isPaused(SubscriptionManager.serverKey(servers[0])), 5_000));
        Assert.True(WaitTestDone(), TestProgress.state.value.phase);
        // Находка порта №8 (исправлено): отложенный активный НЕ инкумбент → тест переключает на второй сервер даже при
        // равной скорости (раньше туннель оставался на отложенном).
        Assert.True(WaitUntil(() => ProxyState.state.value is { running: true } st && st.serverKey == SubscriptionManager.serverKey(servers[1]), 10_000),
            $"не переключился с отложенного: {ProxyState.state.value.label} · {TestProgress.state.value.phase}");
        var s = Snap();
        Assert.Equal(1, s.hiddenCount);                              // отложенный — в счётчике «скрыто»
        Assert.True(Assert.Single(s.all, r => r.name == "srv0").paused);
        Assert.False(Assert.Single(s.all, r => r.name == "srv0").isActive);
        Assert.True(Assert.Single(s.all, r => r.name == "srv1").isActive);

        model.toggleUse(servers[0]);                                  // глаз: снова «использовать»
        Assert.True(WaitUntil(() => !BlocklistStore.current().isPaused(SubscriptionManager.serverKey(servers[0])), 5_000));
        Assert.Equal(0, Snap().hiddenCount);
    }

    [Fact]
    public void Auto_start_connects_last_server_at_once_then_runs_full_test()
    {
        int a = net.StartVlessServer(), b = net.StartVlessServer();
        Import(a, b);
        var last = SubscriptionManager.allServers(ctx)[1];
        LastServerStore.save(ctx, SubscriptionManager.serverKey(last));

        model!.autoStart();
        Assert.True(WaitUntil(() => ProxyState.state.value.serverKey == SubscriptionManager.serverKey(last), 10_000), $"последний сервер не поднят сразу: {ProxyState.state.value.message}");
        Assert.Contains(MonitorLog.state.value, e => (e.text + e.detail).Contains("автозапуск (последний сервер)"));
        Assert.True(WaitUntil(() => Snap().fullTesting || TestProgress.state.value.phase == "Готово", 15_000), "после мгновенной связи не пошёл полный тест");
        Assert.True(WaitTestDone(), TestProgress.state.value.phase);
        Assert.True(ProxyState.state.value.running);

        // Второй раз за процесс — ничего (Kotlin: autoStartDone).
        TestProgress.clear();
        model.autoStart();
        Thread.Sleep(500);
        Assert.False(Snap().fullTesting);
        Assert.Equal("", TestProgress.state.value.phase);
    }

    [Fact]
    public void Auto_start_disabled_in_settings_does_nothing()
    {
        Import(net.StartVlessServer());
        SettingsStore.update(ctx, SettingsStore.current() with { autoStartOnLaunch = false });
        try
        {
            model!.autoStart();
            Thread.Sleep(800);
            Assert.False(ProxyState.state.value.running);
            Assert.False(Snap().fullTesting);
        }
        finally { SettingsStore.update(ctx, SettingsStore.current() with { autoStartOnLaunch = true }); }
    }

    [Fact]
    public void Strict_ip_full_test_does_not_measure_unknown_or_other_countries()
    {
        int de = net.StartVlessServer(), nl = net.StartVlessServer(), unknown = net.StartVlessServer();
        ImportNamed((de, "Germany"), (nl, "PaperVPN_NR"), (unknown, "Amsterdam without metadata"));
        var profiles = SubscriptionManager.allServers(ctx);
        ExitLocationStore.record(ctx, profiles.Single(p => p.remarks == "PaperVPN_NR"), "NL", "test");
        ExitLocationStore.record(ctx, profiles.Single(p => p.remarks == "Germany"), "DE", "test");
        model!.setLocationMode(LocationMode.IP);
        model.setLocation("Нидерланды");
        Assert.Equal("PaperVPN_NR", Assert.Single(Snap().all).name);

        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        var (savedQuick, savedExact) = (FullTestRunner.measureQuick, FullTestRunner.measureExact);
        FullTestRunner.measureQuick = (_, p) => { measured.Add(p.remarks); return 5.0; };
        FullTestRunner.measureExact = (_, p) => { measured.Add(p.remarks); return 5.0; };
        try
        {
            model.onFullTest();
            Assert.True(WaitTestDone(), TestProgress.state.value.phase);
            Assert.Contains("PaperVPN_NR", measured);
            Assert.DoesNotContain("Germany", measured);
            Assert.DoesNotContain("Amsterdam without metadata", measured);
            var after = SubscriptionManager.allServers(ctx);
            Assert.Null(after.Single(p => p.remarks == "Germany").pingMs);
            Assert.Null(after.Single(p => p.remarks == "Amsterdam without metadata").pingMs);
        }
        finally { (FullTestRunner.measureQuick, FullTestRunner.measureExact) = (savedQuick, savedExact); }
    }

    [Fact]
    public void Fastest_connects_first_matching_ip_result_before_rest_of_queue()
    {
        int nl = net.StartVlessServer(), de = net.StartVlessServer();
        var nlLink = $"vless://{LocalTestNet.Uuid}@127.0.0.1:{nl}?type=tcp&security=none#PaperVPN_NR";
        var deLink = $"vless://{LocalTestNet.Uuid}@127.0.0.1:{de}?type=tcp&security=none#Germany";
        net.SubBody = nlLink + "\n" + deLink;
        Assert.NotNull(SubscriptionManager.addUrl(ctx, $"http://127.0.0.1:{net.HttpPort}/sub", "local"));
        model = new MainScreenModel(ctx, ui);
        model.setLocationMode(LocationMode.IP);
        model.setLocation("Нидерланды");
        using var deEntered = new ManualResetEventSlim();
        using var deRelease = new ManualResetEventSlim();
        ExitLocationChecker.checkOverrideForTest = (_, p, _) =>
        {
            if (p.remarks == "PaperVPN_NR") return new ExitLocationResult("NL", "Нидерланды", "test", null);
            deEntered.Set();
            deRelease.Wait(30_000);
            return new ExitLocationResult("DE", "Германия", "test", null);
        };
        var (savedQuick, savedExact) = (FullTestRunner.measureQuick, FullTestRunner.measureExact);
        FullTestRunner.measureQuick = (_, _) => 5.0;
        FullTestRunner.measureExact = (_, _) => 5.0;
        try
        {
            model.onFastest();
            var nlKey = SubscriptionManager.serverKey(VlessParser.parse(nlLink)!);
            Assert.True(WaitUntil(() => ProxyState.state.value.running && ProxyState.state.value.serverKey == nlKey, 20_000),
                "первый NL не подключился до окончания очереди: " + ProxyState.state.value.message);
            Assert.True(deEntered.Wait(5_000));
            Assert.False(Snap().fullTesting);
            deRelease.Set();
            Assert.True(WaitTestDone(), TestProgress.state.value.phase);
        }
        finally
        {
            deRelease.Set();
            (FullTestRunner.measureQuick, FullTestRunner.measureExact) = (savedQuick, savedExact);
        }
    }

    [Fact]
    public void Empty_ip_location_does_not_wait_for_country_discovery()
    {
        var nl = net.StartVlessServer();
        var nlLink = $"vless://{LocalTestNet.Uuid}@127.0.0.1:{nl}?type=tcp&security=none#PaperVPN_NR";
        net.SubBody = nlLink;
        Assert.NotNull(SubscriptionManager.addUrl(ctx, $"http://127.0.0.1:{net.HttpPort}/sub", "local"));
        model = new MainScreenModel(ctx, ui);
        model.setLocationMode(LocationMode.IP);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        ExitLocationChecker.checkOverrideForTest = (_, _, _) =>
        {
            entered.Set();
            release.Wait(30_000);
            return new ExitLocationResult("NL", "Нидерланды", "test", null);
        };
        var (savedQuick, savedExact) = (FullTestRunner.measureQuick, FullTestRunner.measureExact);
        FullTestRunner.measureQuick = (_, _) => 5.0;
        FullTestRunner.measureExact = (_, _) => 5.0;
        try
        {
            model.onFastest();
            Assert.True(entered.Wait(10_000));
            Assert.True(WaitUntil(() => Snap().fullTesting, 10_000), "пустая локация ждёт GeoIP");
            release.Set();
            Assert.True(WaitTestDone(), TestProgress.state.value.phase);
        }
        finally
        {
            release.Set();
            (FullTestRunner.measureQuick, FullTestRunner.measureExact) = (savedQuick, savedExact);
        }
    }

    private sealed class CaptureSink(System.Collections.Concurrent.ConcurrentQueue<string> q) : Log.ILogSink
    {
        public void Write(int priority, string tag, string msg, Exception? tr) => q.Enqueue(Log.Format(priority, tag, msg, tr));
    }
}
