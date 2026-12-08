# csharp-ioxide-user0332

An event-ticketing API implemented in C# with the GenHTTP Ioxide server and
Microsoft.Data.Sqlite using Ubuntu's system SQLite library. It serves HTTP
directly on the configured host and port.

## Files

- `User0332.LoadBear/Program.cs` initializes the db and server.
- `User0332.LoadBear/ApiHandler.cs` routes requests, validates JSON, and
  creates HTTP responses.
- `User0332.LoadBear/EventDatabase.cs` manages db operations and uses a connection pool. It calculates attendance counts at startup
  and updates them after committed RSVP changes.
- `User0332.LoadBear/TokenAuthenticator.cs` verifies auth tokens.
- `User0332.LoadBear/Models.cs` has response data classes.

## Stack and design

- .NET SDK: `10.0.404`
- GenHTTP Ioxide: `11.3.0`
- SpanJson: `4.2.1` for pooled UTF-8 response serialization
- Microsoft.Data.Sqlite.Core: `10.0.0`
- SQLitePCLRaw system SQLite provider: `2.1.11`
- Does not serve behind nginx

The Ioxide server handles connections asynchronously (db ops are still synchronous, though.). SQLite is run with the following options: `journal_mode=WAL`, `synchronous = NORMAL`, `temp_store = MEMORY`, and `mmap_size = 160 MiB`.

We avoid unnecessary allocations on requests by using `ReadOnlySpan/Memory<byte>` rather than allocating a `string` instance where possible, disabling per-request info logging, and serializing JSON to rented `ArrayPool` buffers.

We can guarantee cache correctness for a single running server process because it holds attendance counts in-memory and updates them after each committed RSVP change.

`TryRsvp` also only obtains a write lock if needed (if a spot is available), and makes sure to check if a spot is still available after the write lock is obtained to avoid selling a seat that was sold in between the availability check and the acquiring of the write lock.

## Build and test

Run the following on Ubuntu to setup dotnet and then test the server:

```sh
sudo bash submissions/csharp-ioxide-user0332/install.sh
bash test/run.sh submissions/csharp-ioxide-user0332
```

Dependencies are pinned in the project file and `packages.lock.json`. The
system SQLite library is provided by Ubuntu's `libsqlite3-0` package.
