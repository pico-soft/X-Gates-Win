using XGates.Core.Platform;
using XGates.Core.Subscription;
using XGates.Core.Xray.Link;

namespace XGates.Core.Xray;

public sealed record ExitLocationProgress(bool running, int done, int total, int failed, string lastError)
{
    public int pending => Math.Max(0, total - done);
}

/// <summary>Одна фоновая очередь на обновление подписок; уже проверенные конфигурации сетью не повторяются.</summary>
public sealed class ExitLocationDiscovery
{
    private static readonly MutableStateFlow<ExitLocationProgress> _state = new(new(false, 0, 0, 0, ""));
    public static StateFlow<ExitLocationProgress> state => _state.asStateFlow();

    private readonly Context context;
    private readonly object sync = new();
    private Handle? current;

    public ExitLocationDiscovery(Context context) => this.context = context;

    public Handle run(string? locationQuery, Action<ServerProfile, ExitLocationResult>? onSuccess = null)
    {
        var next = new Handle(context, locationQuery, onSuccess, publish);
        Handle? previous;
        lock (sync) { previous = current; current = next; }
        previous?.cancel();
        next.publishState();
        return next;
    }

    public void cancel()
    {
        Handle? handle;
        lock (sync) handle = current;
        handle?.cancel();
    }

    private void publish(Handle owner, ExitLocationProgress progress)
    {
        lock (sync)
            if (ReferenceEquals(current, owner)) _state.value = progress;
    }

    public sealed class Handle
    {
        private readonly Context context;
        private readonly string? locationQuery;
        private readonly Action<ServerProfile, ExitLocationResult>? onSuccess;
        private readonly Action<Handle, ExitLocationProgress> publisher;
        private readonly object sync = new();
        private readonly PriorityQueue<ServerProfile, int> queue = new();
        private readonly HashSet<string> keys = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource cancellation = new();
        private readonly ManualResetEventSlim finished = new();
        private bool completed;
        private int workers = 6;
        private int done;
        private int total;
        private int failed;

        internal Handle(Context context, string? locationQuery, Action<ServerProfile, ExitLocationResult>? onSuccess,
            Action<Handle, ExitLocationProgress> publisher)
        {
            this.context = context;
            this.locationQuery = locationQuery;
            this.onSuccess = onSuccess;
            this.publisher = publisher;
            for (var i = 0; i < workers; i++) KThread.start(worker, $"exit-location-{i + 1}");
        }

        internal void publishState() { lock (sync) publishLocked(); }

        public void offer(IEnumerable<ServerProfile> profiles)
        {
            lock (sync)
            {
                if (completed || cancellation.IsCancellationRequested) return;
                foreach (var profile in profiles)
                {
                    var key = SubscriptionManager.serverKey(profile);
                    if (!keys.Add(key) || ExitLocationStore.countryCode(key) != null) continue;
                    queue.Enqueue(profile, LocationFilter.discoveryPriority(profile, locationQuery));
                    total++;
                }
                publishLocked();
                System.Threading.Monitor.PulseAll(sync);
            }
        }

        public void complete()
        {
            lock (sync)
            {
                completed = true;
                System.Threading.Monitor.PulseAll(sync);
                if (queue.Count == 0 && done == total) publishLocked();
            }
        }

        public bool wait(int timeoutMs) => finished.Wait(timeoutMs);

        public void cancel()
        {
            lock (sync)
            {
                completed = true;
                queue.Clear();
                cancellation.Cancel();
                System.Threading.Monitor.PulseAll(sync);
            }
        }

        private void worker()
        {
            try
            {
                while (true)
                {
                    ServerProfile profile;
                    lock (sync)
                    {
                        while (queue.Count == 0 && !completed && !cancellation.IsCancellationRequested)
                            System.Threading.Monitor.Wait(sync);
                        if (cancellation.IsCancellationRequested || queue.Count == 0 && completed) return;
                        queue.TryDequeue(out profile!, out _);
                    }
                    ExitLocationResult? result = null;
                    try { result = ExitLocationChecker.check(context, profile, cancellation.Token); }
                    catch (Exception) { }
                    if (result != null && !cancellation.IsCancellationRequested)
                    {
                        ExitLocationStore.record(context, profile, result.countryCode, result.source);
                        SubscriptionManager.applyPingResults(context, new Dictionary<string, int>
                        {
                            [SubscriptionManager.serverKey(profile)] = 0,
                        });
                        try { onSuccess?.Invoke(profile, result); } catch (Exception e) { Log.w("ExitLocationDiscovery", "onSuccess", e); }
                    }
                    lock (sync)
                    {
                        done++;
                        if (result == null) failed++;
                        publishLocked();
                    }
                }
            }
            finally
            {
                lock (sync)
                {
                    workers--;
                    publishLocked();
                    if (workers == 0) finished.Set();
                }
            }
        }

        private void publishLocked() => publisher(this,
            new ExitLocationProgress(workers > 0 && (!completed || done < total), done, total, failed,
                failed > 0 ? $"Не удалось определить страну: {failed}" : ""));
    }
}
