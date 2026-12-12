using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class OsmCoordinationChecks
{
    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Need(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task Canceled(Task task)
    {
        try { await task; } catch (OperationCanceledException) { return; }
        throw new Exception("Expected cancellation");
    }
    private static async Task Limit(Func<Task> run)
    {
        try { await run(); } catch (ServiceLimitException) { return; }
        throw new Exception("Expected coordinator limit");
    }

    public static async Task RunAsync()
    {
        int count = 0;
        async Task Check(string name, Func<Task> run) { await run(); count++; Console.WriteLine("PASS " + name); }

        await Check("Concurrent identical transfers share one factory", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); var release = Signal<int>(); var entered = Signal<int>(); int calls = 0;
            Task<int> Load(CancellationToken _) { calls++; entered.TrySetResult(1); return release.Task; }
            var first = coordinator.RunAsync("same", "https://server.test/api", Load); await entered.Task;
            var second = coordinator.RunAsync("same", "https://server.test/api", Load);
            Need(calls == 1, "Identical work started twice"); release.SetResult(17);
            Need(await first == 17 && await second == 17 && calls == 1, "Shared result changed");
            Need(await coordinator.RunAsync("same", "https://server.test/api", _ => Task.FromResult(23)) == 23, "Completed transfer was cached");
        });
        await Check("Canceling one caller keeps another caller's transfer alive", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); using var cancel = new CancellationTokenSource(); var release = Signal<int>(); var upstreamCanceled = Signal<int>(); int calls = 0;
            Task<int> Load(CancellationToken token) { calls++; token.Register(() => upstreamCanceled.TrySetResult(1)); return release.Task; }
            var first = coordinator.RunAsync("same", "https://server.test/api", Load, cancel.Token);
            var second = coordinator.RunAsync("same", "https://server.test/api", Load);
            cancel.Cancel(); await Canceled(first); Need(!upstreamCanceled.Task.IsCompleted && calls == 1, "One waiter canceled shared work");
            release.SetResult(7); Need(await second == 7, "Remaining waiter lost result");
        });
        await Check("All canceled waiters stop upstream and a replacement cannot join abandoned work", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); using var one = new CancellationTokenSource(); using var two = new CancellationTokenSource();
            var upstreamCanceled = Signal<int>(); var release = Signal<int>(); var replacementEntered = Signal<int>();
            Task<int> Load(CancellationToken token) { token.Register(() => upstreamCanceled.TrySetResult(1)); return release.Task; }
            var first = coordinator.RunAsync("same", "https://server.test/api", Load, one.Token);
            var second = coordinator.RunAsync("same", "https://server.test/api", Load, two.Token);
            one.Cancel(); two.Cancel(); await Task.WhenAll(Canceled(first), Canceled(second)); await upstreamCanceled.Task;
            var replacement = coordinator.RunAsync("same", "https://server.test/api", _ => { replacementEntered.SetResult(1); return Task.FromResult(31); });
            Need(!replacementEntered.Task.IsCompleted, "Canceled runner's origin slot was bypassed");
            release.SetResult(99); Need(await replacement == 31, "Replacement reused an abandoned result");
        });
        await Check("Queued requests are serialized across paths on the same origin", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); var release = Signal<int>(); var queuedEntered = Signal<int>();
            var first = coordinator.RunAsync("a", "https://server.test/api/one", _ => release.Task);
            var second = coordinator.RunAsync("b", "https://server.test/api/two", _ => { queuedEntered.SetResult(1); return Task.FromResult(2); });
            Need(!queuedEntered.Task.IsCompleted, "Same-origin requests ran in parallel"); release.SetResult(1);
            Need(await first == 1 && await second == 2, "Serialized results changed");
        });
        await Check("Separate origins do not block each other", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); var release = Signal<int>();
            var first = coordinator.RunAsync("same", "https://first.test/api", _ => release.Task);
            Need(await coordinator.RunAsync("same", "https://second.test/api", _ => Task.FromResult(2)) == 2, "Unrelated origins were serialized");
            release.SetResult(1); await first;
        });
        await Check("A queued caller's deadline prevents its HTTP factory from starting", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); var release = Signal<int>(); using var cancel = new CancellationTokenSource(); int queuedCalls = 0;
            var first = coordinator.RunAsync("a", "https://server.test/api", _ => release.Task);
            var second = coordinator.RunAsync("b", "https://server.test/api", _ => { queuedCalls++; return Task.FromResult(2); }, cancel.Token);
            cancel.Cancel(); await Canceled(second); release.SetResult(1); await first;
            Need(queuedCalls == 0, "Canceled queued work reached HTTP");
        });
        await Check("Failed transfers can be retried immediately without a poisoned cache", async () =>
        {
            var coordinator = new OsmRequestCoordinator();
            try { await coordinator.RunAsync<int>("same", "https://server.test/api", _ => throw new InvalidDataException("Invalid response")); throw new Exception("Failure hidden"); }
            catch (InvalidDataException) { }
            Need(await coordinator.RunAsync("same", "https://server.test/api", _ => Task.FromResult(5)) == 5, "Failed task reused");
        });
        await Check("Explicit backoff is bounded and callers can cancel during the wait", async () =>
        {
            var coordinator = new OsmRequestCoordinator(maximumBackoff: TimeSpan.FromMinutes(1));
            coordinator.ReportBackoff("https://server.test/api", TimeSpan.FromHours(1));
            var remaining = coordinator.GetRemainingBackoff("https://server.test/another-path");
            Need(remaining > TimeSpan.Zero && remaining <= TimeSpan.FromMinutes(1), "Backoff did not apply to origin or exceeded its cap");
            using var cancel = new CancellationTokenSource(); int calls = 0;
            var run = coordinator.RunAsync("request", "https://server.test/api", _ => { calls++; return Task.FromResult(1); }, cancel.Token);
            Need(calls == 0, "Server backoff was ignored"); cancel.Cancel(); await Canceled(run); Need(calls == 0, "Canceled backoff invoked HTTP");
        });
        await Check("A short bounded backoff expires and does not become a permanent failure", async () =>
        {
            var coordinator = new OsmRequestCoordinator(maximumBackoff: TimeSpan.FromMilliseconds(10));
            coordinator.ReportBackoff("https://server.test/api", TimeSpan.FromHours(1));
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Need(await coordinator.RunAsync("request", "https://server.test/api", _ => Task.FromResult(3), limit.Token) == 3, "Bounded cooldown never expired");
        });
        await Check("Abandoned runners and duplicate waiters remain bounded", async () =>
        {
            var coordinator = new OsmRequestCoordinator(maximumFlights: 1, maximumWaitersPerFlight: 1); using var cancel = new CancellationTokenSource(); var release = Signal<int>();
            var first = coordinator.RunAsync("a", "https://server.test/api", _ => release.Task, cancel.Token);
            await Limit(() => coordinator.RunAsync("a", "https://server.test/api", _ => Task.FromResult(2)));
            cancel.Cancel(); await Canceled(first);
            await Limit(() => coordinator.RunAsync("a", "https://server.test/api", _ => Task.FromResult(2)));
            release.SetResult(1);
        });
        await Check("Active cooldown states are bounded and expired idle origins can be reused", async () =>
        {
            var coordinator = new OsmRequestCoordinator(maximumEndpoints: 1);
            coordinator.ReportBackoff("https://first.test/api", TimeSpan.FromMinutes(1));
            await Limit(() => coordinator.RunAsync("x", "https://second.test/api", _ => Task.FromResult(1)));
            var idle = new OsmRequestCoordinator(maximumEndpoints: 1);
            Need(await idle.RunAsync("x", "https://first.test/api", _ => Task.FromResult(1)) == 1, "First origin failed");
            Need(await idle.RunAsync("x", "https://second.test/api", _ => Task.FromResult(2)) == 2, "Expired idle origin state was not evicted");
        });
        await Check("Pre-cancellation and progress observers cannot poison shared work", async () =>
        {
            var coordinator = new OsmRequestCoordinator(); using var cancel = new CancellationTokenSource(); cancel.Cancel(); int calls = 0;
            await Canceled(Task.Run(() => coordinator.RunAsync("x", "https://server.test/api", _ => { calls++; return Task.FromResult(1); }, cancel.Token)));
            Need(calls == 0, "Pre-canceled request started");
            var release = Signal<int>(); var first = coordinator.RunAsync("a", "https://server.test/api", _ => release.Task);
            var second = coordinator.RunAsync("a", "https://server.test/api", _ => Task.FromResult(2), progress: _ => throw new InvalidOperationException("Observer failed"));
            release.SetResult(4); Need(await first == 4 && await second == 4, "Observer broke shared request");
        });
        Console.WriteLine("OSM coordination checks passed: " + count);
    }
}
