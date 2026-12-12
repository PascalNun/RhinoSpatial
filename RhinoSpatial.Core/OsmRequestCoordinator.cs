namespace RhinoSpatial.Core;

/// <summary>
/// Shares identical active transfers and serializes requests to each HTTP origin.
/// Completed payload caching belongs to the source client, not this coordinator.
/// </summary>
public sealed class OsmRequestCoordinator
{
    private readonly object _sync = new();
    private readonly Dictionary<RequestKey, Flight> _flights = new();
    private readonly Dictionary<string, Endpoint> _endpoints = new(StringComparer.Ordinal);
    private readonly int _maximumFlights;
    private readonly int _maximumEndpoints;
    private readonly int _maximumWaiters;
    private readonly TimeSpan _maximumBackoff;
    private int _activeFlights;

    private sealed record RequestKey(string Endpoint, string Query, Type ResultType);
    private sealed class Endpoint
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal DateTimeOffset Until;
        internal int Users;
    }
    private abstract class Flight
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal int Waiters = 1;
        internal bool Abandoned;
        internal abstract bool IsCompleted { get; }
    }
    private sealed class Flight<T> : Flight
    {
        internal readonly TaskCompletionSource<T> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal override bool IsCompleted => Completion.Task.IsCompleted;
    }

    public OsmRequestCoordinator(int maximumFlights = 64, int maximumEndpoints = 64,
        TimeSpan? maximumBackoff = null, int maximumWaitersPerFlight = 256)
    {
        _maximumBackoff = maximumBackoff ?? TimeSpan.FromMinutes(2);
        if (maximumFlights <= 0 || maximumEndpoints <= 0 || maximumWaitersPerFlight <= 0 ||
            _maximumBackoff <= TimeSpan.Zero || _maximumBackoff.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maximumFlights), "Coordinator limits must be positive and finite.");
        _maximumFlights = maximumFlights;
        _maximumEndpoints = maximumEndpoints;
        _maximumWaiters = maximumWaitersPerFlight;
    }

    /// <summary>
    /// A caller's token covers queueing, cooldown and its wait for the transfer.
    /// The transfer token is canceled only after its last waiter leaves.
    /// </summary>
    public Task<T> RunAsync<T>(string key, string endpoint, Func<CancellationToken, Task<T>> load,
        CancellationToken callerToken = default, Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(load);
        callerToken.ThrowIfCancellationRequested();
        var address = Address(endpoint);
        if (key is null || key.Length > 65536) throw new ServiceLimitException("The OSM request key exceeds 64 KiB.");
        var identity = new RequestKey(address.AbsoluteUri, key, typeof(T));
        Flight<T> flight;
        Endpoint state;
        bool start;
        lock (_sync)
        {
            if (_flights.TryGetValue(identity, out var existing) && !existing.Abandoned && !existing.IsCompleted)
            {
                flight = (Flight<T>)existing;
                if (flight.Waiters >= _maximumWaiters) throw new ServiceLimitException("Too many callers are waiting for the same OSM request.");
                flight.Waiters++;
                state = null!;
                start = false;
            }
            else
            {
                // Count abandoned runners too: a transfer that ignores cancellation
                // must not allow an unbounded sequence of replacements.
                if (_activeFlights >= _maximumFlights) throw new ServiceLimitException("Too many OSM requests are already active or queued.");
                state = GetEndpoint(address.GetLeftPart(UriPartial.Authority));
                state.Users++;
                flight = new Flight<T>();
                _flights[identity] = flight;
                _activeFlights++;
                start = true;
            }
        }
        if (start) _ = ExecuteAsync(identity, state, flight, load, progress);
        else Notify(progress, "OSM: waiting for matching request");
        return WaitAsync(identity, flight, callerToken);
    }

    /// <summary>Records an explicitly advertised server delay, capped to the configured maximum.</summary>
    public void ReportBackoff(string endpoint, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        var origin = Address(endpoint).GetLeftPart(UriPartial.Authority);
        if (delay > _maximumBackoff) delay = _maximumBackoff;
        lock (_sync)
        {
            var state = GetEndpoint(origin);
            var until = DateTimeOffset.UtcNow + delay;
            if (until > state.Until) state.Until = until;
        }
    }

    public TimeSpan GetRemainingBackoff(string endpoint)
    {
        var origin = Address(endpoint).GetLeftPart(UriPartial.Authority);
        lock (_sync)
        {
            if (!_endpoints.TryGetValue(origin, out var state)) return TimeSpan.Zero;
            var remaining = state.Until - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    private async Task<T> WaitAsync<T>(RequestKey key, Flight<T> flight, CancellationToken token)
    {
        try { return await flight.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            var cancel = false;
            lock (_sync)
            {
                flight.Waiters--;
                if (flight.Waiters == 0 && !flight.IsCompleted)
                {
                    flight.Abandoned = true;
                    if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight)) _flights.Remove(key);
                    cancel = true;
                }
            }
            if (cancel)
                try { flight.Cancellation.Cancel(); }
                catch (ObjectDisposedException) { } // The runner may have completed after the lock was released.
                catch (AggregateException) { } // Cancellation callback failures do not undo cancellation or affect other waiters.
        }
    }

    private async Task ExecuteAsync<T>(RequestKey key, Endpoint endpoint, Flight<T> flight,
        Func<CancellationToken, Task<T>> load, Action<string>? progress)
    {
        var entered = false;
        var token = flight.Cancellation.Token;
        T value = default!;
        Exception? error = null;
        var canceled = false;
        try
        {
            if (!endpoint.Gate.Wait(0))
            {
                Notify(progress, "OSM: waiting for endpoint slot");
                await endpoint.Gate.WaitAsync(token).ConfigureAwait(false);
            }
            entered = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                TimeSpan remaining;
                lock (_sync) remaining = endpoint.Until - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                Notify(progress, "OSM: waiting for server backoff");
                await Task.Delay(remaining, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            value = await load(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { canceled = true; }
        catch (Exception ex) { error = ex; }
        finally
        {
            if (entered) endpoint.Gate.Release();
            lock (_sync)
            {
                if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight)) _flights.Remove(key);
                endpoint.Users--;
                _activeFlights--;
            }
            flight.Cancellation.Dispose();
        }
        // Publish only after releasing bookkeeping and the origin slot. A caller
        // retrying immediately after a failure must never rejoin the failed task.
        if (canceled) flight.Completion.TrySetCanceled(token);
        else if (error is not null)
        {
            if (flight.Completion.TrySetException(error)) _ = flight.Completion.Task.Exception;
        }
        else flight.Completion.TrySetResult(value);
    }

    private Endpoint GetEndpoint(string origin)
    {
        if (_endpoints.TryGetValue(origin, out var state)) return state;
        if (_endpoints.Count >= _maximumEndpoints)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var key in _endpoints.Where(p => p.Value.Users == 0 && p.Value.Until <= now).Select(p => p.Key).ToArray()) _endpoints.Remove(key);
            if (_endpoints.Count >= _maximumEndpoints) throw new ServiceLimitException("Too many OSM endpoint states are active or cooling down.");
        }
        return _endpoints[origin] = new Endpoint();
    }
    private static Uri Address(string endpoint)
    {
        if (endpoint is null || endpoint.Length > 4096 || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new ArgumentException("OSM coordination requires an HTTP(S) endpoint without embedded credentials.", nameof(endpoint));
        return uri;
    }
    private static void Notify(Action<string>? progress, string text)
    {
        // A progress observer must not break or abandon somebody else's shared transfer.
        try { progress?.Invoke(text); } catch { }
    }
}
