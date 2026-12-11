using Microsoft.Extensions.Time.Testing;

using PowerSync.Common.Client;
using PowerSync.Common.Client.Connection;
using PowerSync.Common.Client.Sync;
using PowerSync.Common.Client.Sync.Bucket;
using PowerSync.Common.Client.Sync.Stream;
using PowerSync.Common.DB;
using PowerSync.Common.Tests.Utils;
using PowerSync.Common.Tests.Utils.Sync;

namespace PowerSync.Common.Tests.Client.Sync;

/// <summary>
/// dotnet test -v n --framework net8.0 --filter "CheckpointRequestsTests"
/// </summary>
public class CheckpointRequestsTests : IAsyncLifetime
{
    MockSyncService _syncService = null!;
    PowerSyncDatabase _db = null!;

    private static PowerSyncConnectionOptions WithRequests(int? retryDelayMs = null) =>
        new(checkpointMode: new CheckpointMode.Requests(), retryDelayMs: retryDelayMs);

    public async Task InitializeAsync()
    {
        _syncService = new MockSyncService();
        _db = _syncService.CreateDatabase();
        await _db.Init();
    }

    public async Task DisposeAsync()
    {
        await _db.Disconnect();
        await _db.Close();
        _syncService.Close();
        DatabaseUtils.CleanDb(_db.Database.Name);
    }

    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_WarnsCustomConnectorWithoutRequestsEnabled()
    {
        await _db.Connect(new CheckpointRequestConnector());

        var logs = _syncService.Logs;
        Assert.Single(logs);
        Assert.Contains("implements ICustomCheckpointRequestConnector, but Connect() was called without checkpoint requests enabled.", logs[0].Message);
    }

    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_RequestsCheckpointsForUpdates()
    {
        await _db.Connect(new TestConnector(), WithRequests());

        // Every iteration reconciles its checkpoint state with the service before requests are allowed.
        await TestUtils.WaitForAsync(() => _syncService.CheckpointRequests.Count == 1);

        await _db.Execute("INSERT INTO lists (id, name) VALUES (?, ?)", ["id", "local write"]);
        var watched = _db.Watch<NameResult>("SELECT name FROM lists", null, new() { TriggerImmediately = true }).GetAsyncEnumerator();
        await watched.MoveNextAsync();

        Assert.Single(watched.Current);
        Assert.Equal("local write", watched.Current[0].name);

        // The local write should eventually be uploaded, which requests a checkpoint.
        await TestUtils.WaitForAsync(() => _syncService.CheckpointRequests.Count == 2);

        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new()
            {
                LastOpId = 1,
                Buckets = [MockDataFactory.Bucket("a", 1, subscriptions: Array.Empty<object>())],
                WriteCheckpoint = _syncService.LastWriteCheckpoint,
            }
        });
        _syncService.PushLine(new StreamingSyncDataJSON
        {
            Data = new SyncDataBucketJSON
            {
                Bucket = "a",
                Data = [
                    new OplogEntryJSON
                    {
                        Checksum = 0,
                        OpId = 1,
                        ObjectId = "id",
                        ObjectType = "lists",
                        Op = "REMOVE",
                    }
                ]
            }
        });
        _syncService.PushLine(new StreamingSyncCheckpointComplete { CheckpointComplete = new() { LastOpId = "1" } });

        await watched.MoveNextAsync();
        Assert.Empty(watched.Current);
    }

    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_ReportsDownloadErrorWhenRequestingCheckpointFails()
    {
        _syncService.CheckpointRequestsSupported = false;

        // Connect() resolves once connected, which never happens here.
        _ = _db.Connect(new TestConnector(), WithRequests());

        await TestUtils.WaitForAsync(() => _db.CurrentStatus.DataFlowStatus.DownloadError != null);

        Assert.False(_db.CurrentStatus.Connected);
        Assert.Contains("/sync/checkpoint-request", _db.CurrentStatus.DataFlowStatus.DownloadError!.Message);
    }

    /// <summary>
    /// The service is allowed to forget checkpoint requests, so an unapplied one has to be re-posted
    /// until it is. Uses a fake clock to skip the (minimum 10s) retry delay, the same way the JS and
    /// Kotlin equivalents of this test use their frameworks' virtual time.
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task CheckpointRequests_RepostsCurrentCheckpointUntilApplied()
    {
        var time = new FakeTimeProvider();
        await using var fake = new FakeClockDatabase(_syncService, time);

        await fake.Db.Connect(new TestConnector(), WithRequests());

        // Wait for the initial post (seed).
        await AdvanceUntil(time, () => _syncService.CheckpointRequests.Count >= 1);

        await fake.Db.Execute("INSERT INTO lists (id, name) VALUES (?, ?)", ["id", "local write"]);
        await AdvanceUntil(time, () => _syncService.CheckpointRequests.Count >= 2);

        var requested = _syncService.CheckpointRequests[^1];

        // Nothing acknowledged it, so the same id keeps being posted.
        for (var i = 3; i <= 6; i++)
        {
            await AdvanceUntil(time, () => _syncService.CheckpointRequests.Count >= i);
            Assert.Equal(requested, _syncService.CheckpointRequests[^1]);
        }

        // Finally, include the checkpoint.
        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new()
            {
                LastOpId = 0,
                Buckets = [],
                WriteCheckpoint = _syncService.LastWriteCheckpoint,
            }
        });
        _syncService.PushLine(new StreamingSyncCheckpointComplete { CheckpointComplete = new() { LastOpId = "0" } });
        await fake.Db.WaitForFirstSync();

        // Which means we shouldn't keep requesting it.
        var totalRequests = _syncService.CheckpointRequests.Count;
        for (var i = 0; i < 180; i++)
        {
            // Keepalives stop the stream idle timeout from reconnecting, which would post a new request.
            _syncService.PushLine(new StreamingSyncKeepalive { TokenExpiresIn = 3600 });
            await Task.Delay(5);
            time.Advance(TimeSpan.FromSeconds(20));
        }
        await Task.Delay(200);
        Assert.Equal(totalRequests, _syncService.CheckpointRequests.Count);
    }

    /// <summary>
    /// Drives <paramref name="time"/> forward until <paramref name="condition"/> holds, yielding to
    /// the real scheduler in between so the sync loops can make progress.
    /// </summary>
    private async Task AdvanceUntil(
        FakeTimeProvider time,
        Func<bool> condition,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met before the (real time) timeout");
            }

            _syncService.PushLine(new StreamingSyncKeepalive { TokenExpiresIn = 3600 });
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    /// <summary>A database on a fake clock, torn down independently of the shared one.</summary>
    private sealed class FakeClockDatabase : IAsyncDisposable
    {
        public PowerSyncDatabase Db { get; }

        public FakeClockDatabase(MockSyncService syncService, FakeTimeProvider time)
        {
            Db = syncService.CreateDatabase(timeProvider: time);
            Db.Init().GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync()
        {
            var name = Db.Database.Name;
            await Db.Disconnect();
            await Db.Close();
            DatabaseUtils.CleanDb(name);
        }
    }

    /// <summary>
    /// A checkpoint request needs a seeded download iteration, so wanting one has to cut a pending
    /// retry delay short instead of waiting it out.
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task CheckpointRequests_DownloadIsRetriedOnCheckpointRequest()
    {
        await _db.Connect(new TestConnector(), WithRequests(retryDelayMs: 10_000));
        await TestUtils.WaitForAsync(() => _syncService.CheckpointRequests.Count >= 1);

        var iterationsBefore = _syncService.Requests.Count;

        // Destroy the connection by sending a bogus line.
        _syncService.PushLine("""{"checkpoint":{"last_op_id":"invalid line","buckets":[]}}""");
        await TestUtils.WaitForAsync(() => _db.CurrentStatus.DataFlowStatus.DownloadError != null);

        var start = DateTime.UtcNow;
        await _db.Execute("INSERT INTO lists (id, name) VALUES (uuid(), ?)", ["restart plz"]);

        await TestUtils.WaitForAsync(
            () => _syncService.Requests.Count > iterationsBefore,
            TimeSpan.FromSeconds(8));

        var elapsed = DateTime.UtcNow - start;
        Assert.True(
            elapsed < TimeSpan.FromSeconds(8),
            $"Reconnected after {elapsed.TotalSeconds:F1}s, expected the 10s retry delay to be cut short.");
    }

    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_CanUseCheckpointMethodFromConnector()
    {
        var didRequestCheckpoint = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new TestCustomCheckpointsConnector((_, requestId, _) =>
        {
            didRequestCheckpoint.TrySetResult(requestId);
            return Task.FromResult(requestId);
        });

        await _db.Connect(connector, WithRequests());

        Assert.Equal(1, await didRequestCheckpoint.Task);

        // The custom implementation replaces the request to the service.
        Assert.Empty(_syncService.CheckpointRequests);
    }

    /// <summary>
    /// Simulates switching users after the old token expired: the client expects a checkpoint of 100,
    /// which the service wouldn't have for another user yet. Posting the existing id lets the service
    /// recognise that this device + user combination needs higher checkpoint ids.
    /// </summary>
    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_ReconcilesCheckpointStateOnTokenExpiry()
    {
        _syncService.LastWriteCheckpoint = 100;

        await _db.Connect(new TestConnector(), WithRequests(retryDelayMs: 200));
        await TestUtils.WaitForAsync(() => _syncService.CheckpointRequests.Count == 1);

        _syncService.LastWriteCheckpoint = 0;
        _syncService.PushLine(new StreamingSyncKeepalive { TokenExpiresIn = 0 });

        await TestUtils.WaitForAsync(
            () => _syncService.CheckpointRequests.Count >= 2,
            TimeSpan.FromSeconds(10));
        Assert.Equal(100, _syncService.LastWriteCheckpoint);
    }

    /// <summary>
    /// Seeding runs alongside line processing rather than blocking it.
    /// </summary>
    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_ReadsSyncLinesBeforeCheckpointRequestsAreReady()
    {
        var hasInitialRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeInitialRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _syncService.BeforeCheckpointRequestResponse = async () =>
        {
            hasInitialRequest.TrySetResult(true);
            await completeInitialRequest.Task;
        };

        _ = _db.Connect(new TestConnector(), WithRequests());
        await hasInitialRequest.Task;

        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new() { LastOpId = 0, Buckets = [], WriteCheckpoint = 1 }
        });

        await TestUtils.WaitForAsync(() => _db.CurrentStatus.DataFlowStatus.Downloading);
        completeInitialRequest.TrySetResult(true);
    }

    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_FailsWhenDisconnected()
    {
        var exception = await Assert.ThrowsAsync<CheckpointRequestException>(() => _db.RequestCheckpoint());
        Assert.Equal(CheckpointRequestException.Disconnected, exception.Message);
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_FailsWhenConnectedInLegacyMode()
    {
        await _db.Connect(new TestConnector(), new() { CheckpointMode = CheckpointMode.Legacy });

        var exception = await Assert.ThrowsAsync<CheckpointRequestException>(() => _db.RequestCheckpoint());
        Assert.Equal(CheckpointRequestException.Disabled, exception.Message);
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_WaitsUntilDataIsApplied()
    {
        await _db.Connect(new TestConnector(), new() { CheckpointMode = new CheckpointMode.Requests() });

        var checkpoint = await _db.RequestCheckpoint();
        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new Checkpoint { LastOpId = 0, WriteCheckpoint = 2, },
        });
        Assert.False(checkpoint.HasSynced);
        _syncService.PushLine(MockDataFactory.CheckpointComplete("0"));

        await checkpoint.WaitForSync();
        Assert.True(checkpoint.HasSynced);
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_ThrowsOnDisconnectButCanConnectAgain()
    {
        await _db.Connect(new TestConnector(), new() { CheckpointMode = new CheckpointMode.Requests() });
        var checkpoint = await _db.RequestCheckpoint();

        var didThrowCorrectly = false;
        var waitForSyncTask = Task.Run(async () =>
        {
            try
            {
                await checkpoint.WaitForSync();
                // Expected WaitForSync to throw
                didThrowCorrectly = false;
            }
            catch (CheckpointRequestException ex)
            {
                didThrowCorrectly = ex.Message == CheckpointRequestException.Disconnected;
            }
            catch
            {
                didThrowCorrectly = false;
            }
        });

        await _db.Disconnect();
        await waitForSyncTask;
        Assert.True(didThrowCorrectly);

        await _db.Connect(new TestConnector(), new() { CheckpointMode = new CheckpointMode.Requests() });
        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new Checkpoint { LastOpId = 0, WriteCheckpoint = 2, },
        });
        _syncService.PushLine(MockDataFactory.CheckpointComplete("0"));
        await checkpoint.WaitForSync();
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_FailsWhenReconnectingInLegacyMode()
    {
        await _db.Connect(new TestConnector(), new() { CheckpointMode = new CheckpointMode.Requests() });
        var checkpoint = await _db.RequestCheckpoint();

        await _db.Disconnect();
        await _db.Connect(new TestConnector(), new() { CheckpointMode = CheckpointMode.Legacy });

        var exception = await Assert.ThrowsAsync<CheckpointRequestException>(() => checkpoint.WaitForSync());
        Assert.Equal(CheckpointRequestException.Disabled, exception.Message);
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_FailsOnSyncErrors()
    {
        await _db.Connect(new TestConnector(), new() { CheckpointMode = new CheckpointMode.Requests() });
        var checkpoint = await _db.RequestCheckpoint();

        var didThrowCorrectly = false;
        var waitForSyncTask = Task.Run(async () =>
        {
            try
            {
                await checkpoint.WaitForSync();
                // Expected WaitForSync to throw
                didThrowCorrectly = false;
            }
            catch (CheckpointRequestException ex)
            {
                didThrowCorrectly = ex.Message.Contains(CheckpointRequestException.StatusError);
            }
            catch
            {
                didThrowCorrectly = false;
            }
        });

        _syncService.PushLine("not a valid sync line");
        await waitForSyncTask;
        Assert.True(didThrowCorrectly);
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_CanAbortCustomCheckpointRequest()
    {
        var connector = new StagedCheckpointRequestConnector();
        await _db.Connect(connector, WithRequests());
        await TestUtils.WaitForAsync(() => connector.Launched);

        // Simulate the database disconnecting mid-request.
        var disconnectTask = _db.Disconnect();
        connector.Continue();
        await disconnectTask;

        await TestUtils.WaitForAsync(() => connector.Canceled);
        Assert.False(connector.Completed);
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_RequestThrowsIfCanceledImmediately()
    {
        var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        await _db.Connect(new TestConnector(), WithRequests());

        await Assert.ThrowsAsync<OperationCanceledException>(() => _db.RequestCheckpoint(canceledCts.Token));
    }

    [Fact(Timeout = 5000)]
    public async Task CheckpointRequests_WaitForSyncThrowsIfCanceledImmediately()
    {
        var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        await _db.Connect(new TestConnector(), WithRequests());
        var checkpoint = await _db.RequestCheckpoint();

        await Assert.ThrowsAsync<OperationCanceledException>(() => checkpoint.WaitForSync(canceledCts.Token));
    }

    /// <summary>
    /// Cancellation has to reach the in-flight request itself, not just guard the entry point.
    /// </summary>
    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_RequestThrowsIfCanceledWhileInFlight()
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        // The first request is the seed posted by the download iteration, which has to complete
        // before explicit requests are allowed. Only the request under test hangs, so that the
        // retry afterwards can resolve.
        var connector = new TestCustomCheckpointsConnector(async (_, requestId, token) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            return requestId;
        });

        await _db.Connect(connector, WithRequests());

        using var cts = new CancellationTokenSource();
        var request = _db.RequestCheckpoint(cts.Token);
        await blocked.Task;

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        // The exclusive lock has to be released again, otherwise later requests would deadlock.
        Assert.Equal(2, calls);
        var checkpoint = await _db.RequestCheckpoint();
        Assert.False(checkpoint.HasSynced);
        Assert.Equal(3, calls);
    }

    /// <summary>
    /// Requests park until a download iteration has reconciled checkpoint state with the service,
    /// which is another point at which the caller can give up.
    /// </summary>
    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_RequestThrowsIfCanceledWhileWaitingForSeed()
    {
        // A retry delay long enough that only a parked request can wake the download loop.
        await _db.Connect(new TestConnector(), WithRequests(retryDelayMs: 60_000));
        await TestUtils.WaitForAsync(() => _syncService.CheckpointRequests.Count >= 1);

        // Leave the next iteration's seed unanswered, so checkpoint state stays pending.
        var seedStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeSeed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _syncService.BeforeCheckpointRequestResponse = async () =>
        {
            seedStarted.TrySetResult(true);
            await completeSeed.Task;
        };

        // Destroy the connection with a bogus line: checkpoint requests are no longer ready.
        _syncService.PushLine("""{"checkpoint":{"last_op_id":"invalid line","buckets":[]}}""");
        await TestUtils.WaitForAsync(() => _db.CurrentStatus.DataFlowStatus.DownloadError != null);

        using var cts = new CancellationTokenSource();
        var request = _db.RequestCheckpoint(cts.Token);

        // Parking cuts the retry delay short, and the restarted iteration's seed is the one being
        // held up above, so the request is still waiting on it here.
        await seedStarted.Task;
        Assert.False(request.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        completeSeed.TrySetResult(true);
    }

    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_WaitForSyncThrowsIfCanceledWhileWaiting()
    {
        await _db.Connect(new TestConnector(), WithRequests());
        var checkpoint = await _db.RequestCheckpoint();

        var listenersBefore = _db.Events.OnStatusChanged.SubscriberCount();

        using var cts = new CancellationTokenSource();
        var wait = checkpoint.WaitForSync(cts.Token);

        // Nothing has been applied, so the wait is parked on sync status updates.
        await TestUtils.WaitForAsync(() => _db.Events.OnStatusChanged.SubscriberCount() > listenersBefore);
        Assert.False(wait.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(checkpoint.HasSynced);

        // Abandoning a wait doesn't invalidate the request, it can still be awaited again.
        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new Checkpoint { LastOpId = 0, WriteCheckpoint = 2, },
        });
        _syncService.PushLine(MockDataFactory.CheckpointComplete("0"));

        await checkpoint.WaitForSync();
        Assert.True(checkpoint.HasSynced);
    }

    /// <summary>
    /// Cancelling the wait must not take the checkpoint's other waiters down with it.
    /// </summary>
    [Fact(Timeout = 15000)]
    public async Task CheckpointRequests_WaitForSyncCancellationIsPerCaller()
    {
        await _db.Connect(new TestConnector(), WithRequests());
        var checkpoint = await _db.RequestCheckpoint();

        var listenersBefore = _db.Events.OnStatusChanged.SubscriberCount();

        using var cts = new CancellationTokenSource();
        var canceledWait = checkpoint.WaitForSync(cts.Token);
        var survivingWait = checkpoint.WaitForSync();

        // Both waits listen for status updates; neither can be resolved before one is applied.
        await TestUtils.WaitForAsync(() => _db.Events.OnStatusChanged.SubscriberCount() >= listenersBefore + 2);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);
        Assert.False(survivingWait.IsCompleted);

        _syncService.PushLine(new StreamingSyncCheckpoint
        {
            Checkpoint = new Checkpoint { LastOpId = 0, WriteCheckpoint = 2, },
        });
        _syncService.PushLine(MockDataFactory.CheckpointComplete("0"));

        await survivingWait;
        Assert.True(checkpoint.HasSynced);
    }

    private record NameResult(string name) : IFromRow<NameResult>
    {
        public static NameResult FromRow(IQueryRow row) => new(row.GetString("name"));
    }
}

class CheckpointRequestConnector : TestConnector, ICustomCheckpointRequestConnector
{
    public Task<long> PostCheckpointRequest(string clientId, long requestId, CancellationToken token)
    {
        return Task.FromResult(requestId);
    }
}

// Runs a single, multi-stage PostCheckpointRequest call.
class StagedCheckpointRequestConnector(bool enableConsole = false) : TestConnector, ICustomCheckpointRequestConnector
{
    private readonly bool _enableConsole = enableConsole;

    private readonly TaskCompletionSource _continueTcs = new();

    private bool _launched = false;
    private bool _completed = false;
    private bool _canceled = false;

    public bool Launched
    {
        get { lock (_lock) { return _launched; } }
        private set { lock (_lock) { _launched = value; } }
    }
    public bool Completed
    {
        get { lock (_lock) { return _completed; } }
        private set { lock (_lock) { _completed = value; } }
    }
    public bool Canceled
    {
        get { lock (_lock) { return _canceled; } }
        private set { lock (_lock) { _canceled = value; } }
    }

    private readonly object _lock = new();

    public void Continue()
    {
        _continueTcs.TrySetResult();
    }

    private void ThrowIfCancellationRequested(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            Debug("Cancellation requested, throwing OperationCanceledException.");
            Canceled = true;
            throw new OperationCanceledException();
        }
    }

    // Used to debug and diagnose a malformed test.
    private void Debug(string message)
    {
        if (_enableConsole)
            Console.WriteLine($"[CheckpointRequestConnector] {message}");
    }

    public async Task<long> PostCheckpointRequest(string clientId, long requestId, CancellationToken token)
    {
        Launched = true;
        Debug("Launched.");

        ThrowIfCancellationRequested(token);
        Debug("First guard cleared, awaiting continue...");

        await _continueTcs.Task;
        Debug("Continue received.");
        ThrowIfCancellationRequested(token);
        Debug("Second guard cleared.");

        Completed = true;
        Debug("Completed.");

        return requestId;
    }
}
