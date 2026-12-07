using Newtonsoft.Json;

using PowerSync.Common.Client;
using PowerSync.Common.Client.Sync.Bucket;
using PowerSync.Common.Client.Sync.Stream;
using PowerSync.Common.DB;
using PowerSync.Common.DB.Crud;
using PowerSync.Common.DB.Schema;
using PowerSync.Common.DB.Schema.Attributes;

using PowerSync.Common.Tests.Utils;
using PowerSync.Common.Tests.Utils.Sync;

namespace PowerSync.Common.Tests.DB;

/// <summary>
/// Tests for managed tables (<see cref="TableOptions.Direct"/>).
///
/// The core extension creates, migrates and syncs managed tables, so these are mostly smoke tests,
/// ported from the other PowerSync SDKs.
///
/// dotnet test -v n --framework net10.0 --filter "ManagedTableTests"
/// </summary>
public class ManagedTableTests : IAsyncLifetime
{
    private string _dbName = "";
    private PowerSyncDatabase _db = null!;
    private MockSyncService? _syncService;

    public Task InitializeAsync()
    {
        _dbName = DatabaseUtils.NewDbName();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisconnectAndClear();
            await _db.Close();
            _db = null!;
        }
        _syncService?.Close();
        if (_dbName != null)
        {
            DatabaseUtils.CleanDb(_dbName);
            _dbName = "";
        }
    }

    private static Table UsersTable(TableOptions options) =>
        new("users", new Dictionary<string, ColumnType> { ["name"] = ColumnType.Text }, options);

    // Ported from the JS (Table.test.ts), Kotlin (TableTest.kt) and Swift (TableTests.swift) SDKs.
    [Fact]
    public void Validate_RejectsViewNameOverride()
    {
        UsersTable(new TableOptions { Direct = true }).Validate();

        var ex = Assert.Throws<Exception>(() => UsersTable(new TableOptions { Direct = true, ViewName = "forbidden" }).Validate());
        Assert.Equal("Managed table users can't use a view name override.", ex.Message);
    }

    [Fact]
    public void Validate_RejectsDirectOnRawTables()
    {
        var table = new RawTable("users", new RawTableSchema { Options = new TableOptions { Direct = true } });

        var ex = Assert.Throws<Exception>(table.Validate);
        Assert.Contains("Raw tables can't be managed tables", ex.Message);
    }

    [Fact]
    public void Schema_SerializesManagedTableToJSON()
    {
        object expectedJson = new
        {
            tables = new List<object>
            {
                new
                {
                    name = "users",
                    columns = new List<object> { new { name = "name", type = "Text" } },
                    view_name = (string?)null,
                    direct = true,
                    indexes = new List<object>(),
                    local_only = false,
                    insert_only = false,
                    ignore_empty_update = false,
                    include_metadata = false,
                },
            },
            raw_tables = new List<object>()
        };
        var schema = new Common.DB.Schema.Schema(UsersTable(new TableOptions { Direct = true }));

        Assert.Equal(JsonConvert.SerializeObject(expectedJson), JsonConvert.SerializeObject(schema));
    }

    [Table("users", Direct = true)]
    class ManagedUser
    {
        public string id { get; set; } = "";

        public string name { get; set; } = "";
    }

    [Fact]
    public void AttributeParser_ParsesDirect()
    {
        var table = new AttributeParser(typeof(ManagedUser)).ParseTable();

        Assert.True(table.Direct);
        Assert.True(table.Options.Direct);
    }

    // Ported from the JS, Dart and Swift sync tests, combined with RawTableDoesNotCreateViews.
    [Fact(Timeout = 5000)]
    public async Task CreatesTableInsteadOfView()
    {
        NewDatabase(new Common.DB.Schema.Schema(UsersTable(new TableOptions { Direct = true })));

        var type = await _db.Get("pragma table_list(users)", null, row => row.GetString("type"));
        Assert.Equal("table", type);

        long internalTableCount = await _db.Get(@"
            SELECT count(*) AS count
            FROM sqlite_master
            WHERE name = 'ps_data__users'
               OR name = 'ps_data_local__users'", null, row => row.GetLong("count"));
        Assert.Equal(0L, internalTableCount);
    }

    [Table("users")]
    class DefaultUser
    {
        public string id { get; set; } = "";

        public string name { get; set; } = "";
    }

    // Direct is optional: leaving it out keeps the default managed view over a JSON store.
    [Fact(Timeout = 5000)]
    public async Task OmittingDirectKeepsManagedView()
    {
        Assert.False(new TableOptions().Direct);
        Assert.False(new Table("users", new Dictionary<string, ColumnType> { ["name"] = ColumnType.Text }).Direct);
        Assert.False(new AttributeParser(typeof(DefaultUser)).ParseTable().Direct);

        NewDatabase(new Common.DB.Schema.Schema(new Table("users", new Dictionary<string, ColumnType> { ["name"] = ColumnType.Text })));

        var type = await _db.Get("pragma table_list(users)", null, row => row.GetString("type"));
        Assert.Equal("view", type);

        long internalTableCount = await _db.Get(
            "SELECT count(*) AS count FROM sqlite_master WHERE type = 'table' AND name = 'ps_data__users'",
            null, row => row.GetLong("count"));
        Assert.Equal(1L, internalTableCount);
    }

    // Ported from the JS (sync.test.ts) and Dart (in_memory_sync_test.dart) "direct tables" tests.
    [Fact(Timeout = 15000)]
    public async Task SyncsRowsAndTracksLocalWrites()
    {
        NewSyncedDatabase(new Common.DB.Schema.Schema(UsersTable(new TableOptions { Direct = true })));

        await _db.Connect(new TestConnector());
        PushPut(opId: 1, data: """{"name": "synced user"}""");
        await _db.WaitForFirstSync();

        var synced = Assert.Single(await _db.GetAll<UserRow>("SELECT id, name FROM users"));
        Assert.Equal("user", synced.id);
        Assert.Equal("synced user", synced.name);

        await _db.Disconnect();

        await _db.Execute("UPDATE users SET name = ?", ["local user"]);
        var updated = Assert.Single(await _db.GetAll<UserRow>("SELECT id, name FROM users"));
        Assert.Equal("local user", updated.name);

        var tx = await _db.GetNextCrudTransaction();
        Assert.NotNull(tx);
        var entry = Assert.Single(tx.Crud);
        Assert.Equal(UpdateType.PATCH, entry.Op);
        Assert.Equal("users", entry.Table);
        Assert.Equal("user", entry.Id);
        Assert.Equal(new Dictionary<string, object> { ["name"] = "local user" }, entry.OpData);
    }

    // .NET-specific: watched queries resolve changed tables through WatchManager, which must also
    // match managed tables (their SQLite table has the plain table name, without a ps_data__ prefix).
    [Fact(Timeout = 5000)]
    public async Task WatchedQueriesUpdateOnLocalWrites()
    {
        NewDatabase(new Common.DB.Schema.Schema(UsersTable(new TableOptions { Direct = true })));

        var query = _db.Watch<UserRow>("SELECT id, name FROM users", null, new() { TriggerImmediately = true }).GetAsyncEnumerator();
        await query.MoveNextAsync();
        Assert.Empty(query.Current);

        await _db.Execute("INSERT INTO users (id, name) VALUES (?, ?)", ["user", "local user"]);

        await query.MoveNextAsync();
        var row = Assert.Single(query.Current);
        Assert.Equal("user", row.id);
        Assert.Equal("local user", row.name);
    }

    private class UserRow : IFromRow<UserRow>
    {
        public string id { get; set; } = "";
        public string? name { get; set; }

        public static UserRow FromRow(IQueryRow row) => new()
        {
            id = row.GetString("id"),
            name = row.GetStringOrNull("name"),
        };
    }

    private void PushPut(long opId, string data)
    {
        _syncService!.PushLine(MockDataFactory.Checkpoint(opId, [MockDataFactory.Bucket("a", (int)opId, subscriptions: Array.Empty<object>())]));
        _syncService.PushLine(new StreamingSyncDataJSON
        {
            Data = new SyncDataBucketJSON
            {
                Bucket = "a",
                Data =
                [
                    new OplogEntryJSON
                    {
                        Checksum = 0,
                        OpId = opId,
                        Op = "PUT",
                        ObjectId = "user",
                        ObjectType = "users",
                        Data = data,
                    }
                ]
            }
        });
        _syncService.PushLine(MockDataFactory.CheckpointComplete(opId.ToString()));
    }

    private void NewDatabase(Common.DB.Schema.Schema schema)
    {
        _db = new PowerSyncDatabase(new PowerSyncDatabaseOptions()
        {
            Database = new SQLOpenOptions()
            {
                DbFilename = _dbName,
            },
            Schema = schema,
        });
    }

    private void NewSyncedDatabase(Common.DB.Schema.Schema schema)
    {
        _syncService = new MockSyncService();
        _db = _syncService.CreateDatabase(dbFilename: _dbName, schema: schema);
    }
}
