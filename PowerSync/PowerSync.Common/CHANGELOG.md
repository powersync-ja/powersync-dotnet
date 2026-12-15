# PowerSync.Common Changelog

## 1.1.0 (unreleased)

- Add support for [managed tables](https://docs.powersync.com/client-sdks/advanced/performance-optimization#managed-views-vs-managed-tables) (beta): set `Direct = true` in `TableOptions` or on the `[Table]` attribute to store a table as plain SQLite rows instead of a view over a JSON store.
- Update the PowerSync core extension to [0.5.5](https://github.com/powersync-ja/powersync-sqlite-core/releases/tag/v0.5.5).
- Require version 0.5.4 or later of the PowerSync core extension.
- Reconnect when the sync stream receives nothing for 30 seconds. The service sends a keepalive line every 20 seconds, so a stream that died without closing (e.g. after a network change) was reported as connected indefinitely.
- Fix `GetUploadQueueStats(true)` reporting 20 bytes per entry instead of the size of the queued data.

## 1.0.1

- Full release.
- **Breaking:** Reworked the query API.
  - `GetAll`, `GetOptional`, `Get` and `Watch` no longer use Dapper or return `dynamic`, and Dapper is no longer a dependency. Each method now has three overloads:
    - Untyped: returns a `QueryResult` (`GetAll`, `Watch`) or `IQueryRow` (`Get`, `GetOptional`), with typed getters such as `GetString("name")` and `GetLongOrNull("count")`.
    - Mapper: takes `parameters` and a `SqlMapper<T>` delegate, e.g. `db.GetAll(sql, null, row => row.GetString("id"))`.
  - **Breaking:** `IFromRow<T>`: for types implementing `static T FromRow(IQueryRow row)`, e.g. `db.GetAll<Todo>(sql)`.
  - **Breaking:** `GetAll<T>` and `Watch<T>` now return `List<T>` instead of `T[]`.
  - Schema types with `[Column]` attributes are no longer hydrated automatically when queried; implement `IFromRow<T>` or pass a mapper.
  - Column names are now matched case-insensitively when reading `IQueryRow` values, like SQLite identifiers.

```csharp
// Old, using Dapper:
public class TodoItem
{
    public string Id { get; set; }

    public string? Description { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    public bool Completed { get; set; }
}

// Relies on Dapper queries + custom wrappers, therefore:
// - Runs slower
// - Uses more memory
// - Relies on System.Reflection.Emit
TodoItem[] todoItems = await db.GetAll<TodoItem>("SELECT * FROM todos");

// New, using `SqlMapper`:
List<TodoItem> todoItems = await db.GetAll<TodoItem>(
    "SELECT * FROM todos",
    null,
    (row) => new TodoItem {
        Id = row.GetString("id"),
        Description = row.GetStringOrNull("description"),
        CreatedAt = row.GetDateTime("created_at"),
        Completed = row.GetBool("completed"),
    }
);

// Or using `IFromRow<T>`:
public class TodoItem : IFromRow<TodoItem>
{
    public string Id { get; set; }
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool Completed { get; set; }

    public static TodoItem FromRow(IQueryRow row) => new TodoItem
    {
        Id = row.GetString("id"),
        Description = row.GetStringOrNull("description"),
        CreatedAt = row.GetDateTime("created_at"),
        Completed = row.GetBool("completed"),
    };
}

List<TodoItem> todoItems = await db.GetAll<TodoItem>("SELECT * FROM todos");
```

- Fix `CheckpointRequest.WaitForSync()` failing with a "disconnected" error instead of the sync error when a sync iteration fails. The download error is now reported before the status changes to disconnected.
- `PowerSyncDatabase.OnChange` now returns the underlying raw table name instead of the view name to mirror PowerSync JS.
- Use `long` for op IDs instead of `string`. This affects the types returned by some methods used in `PowerSyncBackendConnector.UploadData`, namely `PowerSyncDatabase.GetNextCrudTransaction()` and `PowerSyncDatabase.GetCrudBatch()`, as well as `ICustomCheckpointRequestConnector.PostCheckpointRequest`.
- Bundle and load native libraries on Android, iOS, and MacCatalyst. This allows `PowerSync.Common` to fully replace `PowerSync.Maui`.
- Support tables created outside of PowerSync via `RawTable`. For more information, see [Raw Tables](https://docs.powersync.com/usage/use-case-examples/raw-tables).
- Introduce `IAuthenticator` and `IMutationUploader` as superinterfaces of `IPowerSyncBackendConnector`, and make `ICustomCheckpointRequestConnector` inherit from `IAuthenticator`. If your connector implemented only `ICustomCheckpointRequestConnector`, also implement `IPowerSyncBackendConnector`.
- Allow connecting in download-only or upload-only mode (through overloads of `Connect()`).
- Update the PowerSync SQLite core extension to 0.5.4.
- The SDK now registers update hooks using functions provided by the core extension, leading to the removal of `INotification`/`IBatchedUpdateNotification` in favor of plainly returning `HashSet<string>`.
- Add a `soft` parameter to `PowerSyncDatabase.DisconnectAndClear()` to clear data from public tables while keeping an internal sync checkpoint for a faster next sync.

## 1.0.0 (unlisted)

- Accidental release (mirror of 0.1.2). Use 1.0.1 instead.

## 0.1.5

- Update the PowerSync SQLite core extension to 0.5.3.
  - Fix a transaction affecting both insert-only and regular tables being recorded as two transaction ids.
  - Improve error messages for errors originating from the core extension.
- Add `PowerSyncConnectionOptions.CheckpointMode`. When set to `CheckpointMode.Requests()`, the connection manager uses a new protocol for checkpoints after crud uploads with better support for switching users.
- Add `PowerSyncDatabase.RequestCheckpoint()`, which can be used to request sync updates explicitly and wait for those to complete.

## 0.1.4

- Update the PowerSync SQLite core extension to 0.5.2.
- Fix "No iteration is active" errors when a sync iteration ends
- (internal) Move watched query handling out of `PowerSyncDatabase` into a dedicated `WatchManager`. `Watch` and `OnChange` are now thin wrappers over it.

## 0.1.3

- **Breaking:** Made `Table.Name` non-nullable (default ""). This change may affect 0% of users, but it is technically a breaking change.
- Add support for loading custom SQLite extensions via `MDSQLiteOptions.Extensions`.
- Fix streaming sync retry loop reconnecting with no delay after an exception, ignoring `RetryDelayMs`.
- Lock `MDSQLiteConnection._updateBuffer` to fix a rare issue with high-frequency local writes while syncing.
- (internal) Remove `Compiled*` classes in favor of working with `Table` and `Schema` objects directly.

## 0.1.2

- Add support for MacCatalyst.
- Add support for .NET 9.0. Supported targets now also include `net9.0`, `net9.0-android`, `net9.0-ios`, and `net9.0-maccatalyst`.
- Update the PowerSync SQLite core extension to 0.4.13.
- Add support for offline-first file attachments via `AttachmentQueue`. See `Attachments/README.md`.

## 0.1.1

- Support Windows ARM.
- Update the PowerSync SQLite core extension to 0.4.12.

## 0.1.0

- Beta release.

## 0.0.11-alpha.1

- Implemented throttling for `Watch<T>` and `OnChange` (default 30ms).
- `StatusUpdated` and `StatusChanged` now both emit `SyncStatus` objects instead of just `StatusChanged`.
- Converted most instances of a class inheriting from `EventStream<T>` into a class with an `EventManager` property called `Events`. This allows for subscribing to individual events instead of subscribing to all events and then filtering events manually.

```csharp
// Old
var listener = db.Listen(cts.Token);
foreach (PowerSyncDBEvent update in listener)
{
    // Manually filter updates
    if (update.StatusChanged != null)
    {
        Console.WriteLine("status changed: " + update.StatusChanged!);
    }
}

// Old (async)
var listener = db.ListenAsync(cts.Token);
await foreach (PowerSyncDBEvent update in listener)
{
    // Manually filter updates
    if (update.StatusChanged != null)
    {
        Console.WriteLine("status changed: " + update.StatusChanged!);
    }
}

// New
var listener = db.Events.OnStatusChanged.Listen(cts.Token);
await foreach (PowerSyncDBEvents.StatusChanged update in listener)
{
    // Events are filtered inherently
    Console.WriteLine("status changed: " + update.Status);
}

// New (async) - recommended for most use cases
var listener = db.Events.OnStatusChanged.ListenAsync(cts.Token);
await foreach (PowerSyncDBEvents.StatusChanged update in listener)
{
    // Events are filtered inherently
    Console.WriteLine("status changed: " + update.Status);
}
```

- Pool read connections in `MDSQLiteAdapter`, improving performance in any case where multiple queries run simultaneously (eg. via `Watch`). The number of connections can be set via `MDSQLiteOptions.ReadPoolSize` and defaults to 5.
- Updated to the latest version (0.4.11) of the core extension.
- `MDSQLiteConnection` now runs query operations on another thread, which stops the caller thread from blocking.
- Removed the `RunListener` and `RunListenerAsync` APIs from `IEventStream`. Users are encouraged to use the `Listen` or `ListenAsync` APIs instead (`RunListener` itself was implemented using the `Listen` API).
- Changed the `PowerSyncDatabase.Watch` syntax to return an IAsyncEnumerable instead of accepting a callback. This allows users to handle database changes when they are ready instead of us eagerly running the callback as soon as a change is detected.

```csharp
// Optional cancellation token
var cts = new CancellationTokenSource();

// Register listener synchronously on the calling thread...
var listener = db.Watch<Todo>(
    "SELECT * FROM todos",
    [],
    new SQLWatchOptions { Signal = cts.Token }
);

// ...then listen to changes on another thread
_ = Task.Run(async () =>
{
    await foreach (var result in listener)
    {
        Console.WriteLine($"Number of todos: {result.Length}");
    }
}, cts.Token);

// Stop watching by cancelling token
cts.Cancel();
```

## 0.0.10-alpha.1

- Fixed watched queries sometimes resolving to the wrong underlying tables after a schema change.
- Fixed some properties in Table not being public when they are meant to be.
- Fixed a bug where custom indexes were not being sent to the PowerSync SQLite extension.
- Added a new model-based syntax for defining the PowerSync schema (the old syntax is still functional). This syntax uses classes marked with attributes to define the PowerSync schema. The classes can then also be used for queries later on.

```csharp
using PowerSync.Common.DB.Schema;
using PowerSync.Common.DB.Schema.Attributes;

[
    Table("todos"),
    Index("list", ["list_id"])
]
public class Todo
{
    [Column("id")]
    public string TodoId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("name")]
    public string Name { get; set; }

    [Column("description")]
    public string? Description { get; set; }

    [Column("completed")]
    public bool Completed { get; set; }
}

public class Schema
{
    public static Schema AppSchema = new Schema(typeof(Todo));
}

// Usage
var todos = powerSync.GetAll<Todo>("SELECT * FROM todos");
```

## 0.0.9-alpha.1

- _Breaking:_ Further updated schema definition syntax.
  - Renamed `Schema` and `Table` to `CompiledSchema` and `CompiledTable` and renamed `SchemaFactory` and `TableFactory` to `Schema` and `Table`.
  - Made `CompiledSchema` and `CompiledTable` internal classes.
  - These are the last breaking changes to schema definition before entering beta.

```csharp
public static Table Assets = new Table
{
    Name = "assets",
    Columns =
    {
        ["make"] = ColumnType.Text,
        ["model"] = ColumnType.Text,
        // ...
    },
    Indexes =
    {
        ["makemodel"] = ["make", "model"],
    },
};

public static Table Customers = new Table
{
    Name = "customers",
    Columns =
    {
        ["name"] = ColumnType.Text,
    },
};

public static Schema PowerSyncSchema = new Schema(Assets, Customers);
```

## 0.0.8-alpha.1

- Updated the syntax for defining the app schema to use a factory pattern.
- Add support for [sync streams](https://docs.powersync.com/sync/streams/overview).
- Return an `IDisposable` from `PowerSync.Watch`, allowing for easier cancellation of watched queries.
- Replaced the old JSON-based method of extracting type information from queries with using Dapper internally for queries, improving memory usage and execution time for querying.
- Added non-generic overloads for `GetAll()`, `GetOptional()`, `Get()`, `Watch()` which return `dynamic`:

```csharp
dynamic asset = db.Get("SELECT id, description, make FROM assets");
Console.WriteLine($"Asset ID: {asset.id}");
```

## 0.0.7-alpha.1

- Added fallback to check the application's root directory for the PowerSync extension - fixing compatibility with WPF/WAP, .NET Framework <= 4.8, and other platforms that flatten DLLs into the base folder.
- Added `ExecuteBatch()` implementation.
- Added `GetUploadQueueStats()` to `PowerSyncDatabase`.
- Altered query methods, `Execute()`, `GetAll()`, `GetOptional()`, `Get()`, `Watch()`, to support null parameters in their parameters list, for example:

```csharp
db.Execute(
    "INSERT INTO assets(id, description, make) VALUES(?, ?, ?)",
    [id, name, null] // last parameter is an explicit null value
);
```

## 0.0.6-alpha.1

- Updated to the latest version (0.4.10) of the core extension.
- Dropping support for the legacy C# sync implementation.
- Add `trackPreviousValues` option on `TableOptions` which sets `CrudEntry.PreviousValues` to previous values on updates.
- Add `trackMetadata` option on `TableOptions` which adds a `_metadata` column that can be used for updates. The configured metadata is available through `CrudEntry.Metadata`.
- Add `ignoreEmptyUpdates` option on `TableOptions` which skips creating CRUD entries for updates that don't change any values.
- Reporting progress information about downloaded rows. Sync progress is available through `SyncStatus.DownloadProgress()`.
- Support bucket priorities.
- Report `PriorityStatusEntries` on `SyncStatus`.
- Added ability to specify `AppMetadata` for sync/stream requests.

Note: This requires a PowerSync service version `>=1.17.0` in order for logs to display metadata.

```csharp
db.Connect(connector, new PowerSync.Common.Client.Sync.Stream.PowerSyncConnectionOptions
{
    // This will be included in PowerSync service logs
    AppMetadata = new Dictionary<string, string>
    {
        { "app_version", myAppVersion },
    }
});
```

## 0.0.5-alpha.1

- Using the latest version (0.4.9) of the core extension, it introduces support for the Rust Sync implementation and also makes it the default - users can still opt out and use the legacy C# sync implementation as option when calling `connect()`.

## 0.0.4-alpha.1

- Fixed MAUI issues related to extension loading when installing package outside of the monorepo.

## 0.0.3-alpha.1

- Minor changes to accommodate PowerSync.MAUI package extension.

## 0.0.2-alpha.2

- Updated core extension to v0.3.14
- Loading last synced time from core extension
- Expose upload and download errors on SyncStatus
- Improved credentials management and error handling. Credentials are invalidated when they expire or become invalid based on responses from the PowerSync service. The frequency of credential fetching has been reduced as a result of this work.

## 0.0.2-alpha.1

- Introduce package. Support for Desktop .NET use cases.

### Platform Runtime Support Added

- linux-arm64
- linux-x64
- osx-arm64
- osx-x64
- wind-x64
