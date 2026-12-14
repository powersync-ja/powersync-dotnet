using Microsoft.Extensions.Time.Testing;

using PowerSync.Common.Client;
using PowerSync.Common.Client.Sync.Stream;
using PowerSync.Common.Tests.Utils;
using PowerSync.Common.Tests.Utils.Sync;

namespace PowerSync.Common.Tests.Client.Sync;

/// <summary>
/// dotnet test -v n --framework net10.0 --filter "StreamIdleTimeoutTests"
/// </summary>
public class StreamIdleTimeoutTests : IAsyncLifetime
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMilliseconds(StreamingSyncImplementation.STREAM_IDLE_TIMEOUT_MS);

    MockSyncService syncService = null!;
    FakeTimeProvider time = null!;
    PowerSyncDatabase db = null!;

    public async Task InitializeAsync()
    {
        syncService = new MockSyncService();
        time = new FakeTimeProvider();
        db = syncService.CreateDatabase(timeProvider: time);
        await db.Init();
    }

    public async Task DisposeAsync()
    {
        await db.Disconnect();
        syncService.Close();
        await db.Close();
        DatabaseUtils.CleanDb(db.Database.Name);
    }

    [Fact(Timeout = 30000)]
    public async Task ReconnectsWhenTheSyncStreamStopsSendingData()
    {
        await db.Connect(new TestConnector());
        Assert.True(db.CurrentStatus.Connected);

        await Advance(IdleTimeout - TimeSpan.FromSeconds(1));
        Assert.True(db.CurrentStatus.Connected);
        Assert.Null(db.CurrentStatus.DataFlowStatus.DownloadError);
        Assert.Single(syncService.Requests);

        await AdvanceUntil(() => db.CurrentStatus.DataFlowStatus.DownloadError != null);
        Assert.False(db.CurrentStatus.Connected);
        var error = Assert.IsType<TimeoutException>(db.CurrentStatus.DataFlowStatus.DownloadError);
        Assert.Contains("No data received on the sync stream", error.Message);

        await AdvanceUntil(() => syncService.Requests.Count == 2 && db.CurrentStatus.Connected);
    }

    [Fact(Timeout = 30000)]
    public async Task KeepsASyncStreamThatReceivesKeepalives()
    {
        await db.Connect(new TestConnector());

        for (var i = 0; i < 5; i++)
        {
            await Advance(TimeSpan.FromSeconds(20));
            syncService.PushLine(new StreamingSyncKeepalive { TokenExpiresIn = 3600 });
        }

        Assert.Single(syncService.Requests);
        Assert.True(db.CurrentStatus.Connected);
        Assert.Null(db.CurrentStatus.DataFlowStatus.DownloadError);
    }

    private async Task Advance(TimeSpan duration)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromSeconds(1))
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    private async Task AdvanceUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met before the (real time) timeout");
            }

            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }
}
