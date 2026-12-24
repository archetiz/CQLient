# CQLient

A desktop client for ScyllaDB and Apache Cassandra, built with C#, .NET 11 and Avalonia.

## Run

```
dotnet run --project src/CQLient.App
```

Choose **New connection…** and enter `host:port`. For a Docker container with random ports, `docker port <container> 9042` shows the current one.

## Features

- **Explore:** keyspaces, tables, views, indexes, types, functions, aggregates and columns, with search. Right-click, or use **Actions**, for what each item offers.
- **Types and indexes:** open one for its fields or target, its CQL, and links to the tables, views and types that use it. A type can get new fields, and its fields can be renamed.
- **Functions and aggregates:** open one for its arguments, its CQL and what it uses or is used by. **New function…** and **New aggregate…** on a keyspace open a working example in a query tab, in Java for Cassandra and Lua for ScyllaDB. The server must allow user-defined functions.
- **Data:** the query sits above its paged results; edit it and run it again, or let the filter bar write it. On a vector column with an index, the `ANN OF` filter finds the nearest rows. Results stay editable while they contain the whole primary key and only plain columns of the table. Edit cells in place, add, duplicate and delete rows, then review the exact CQL before it runs. Inserts and updates can be given a TTL, after which they expire, and all changes can be applied together as a batch. New rows can generate their key values (UUIDs, numbers, dates).
- **Query:** schema-aware completion, several statements per tab, consistency level, tracing, history, and opening and saving `.cql` files. Each tab has its own keyspace.
- **Sessions:** **Save session…** at the bottom writes the open tabs, with their queries, filters and options, to a `.cqlsession` file; **Open session…** adds its tabs to the open ones and connects where needed. Open tabs are also kept in the background: **Reopen last session** brings back those of the previous run. Closing the window with changes that are not in a session file offers to save them. Table tabs load their rows again; query tabs wait for you to run them.
- **Charts:** bar, line, scatter and histogram over the loaded rows, saved as PNG.
- **Export:** CSV, JSON or CQL `INSERT` statements, for the loaded rows or everything that matches.
- **Schema:** create, alter and drop. Indexes can be storage-attached (SAI, Cassandra 5) or for vector search. Right-click a table to add an index or a materialized view to it, or a table or view to change its options: comment, compaction, compression, caching and more. Only what you change is sent. Dropping an object or emptying a table asks you to type its name; dropping a column asks for the word "delete".
- **Roles and permissions:** in the menu of a connection. Create, alter and drop roles, and grant or revoke roles and permissions. Before a role is dropped or something is revoked, you see which other roles that affects. The server must have authentication and authorization turned on, and shows only what your user may see. Passwords are hidden in the CQL shown and are not kept in the history or in session files.
- **Layout:** drag a panel by its dotted grip (the **Explorer** title, the query or results of a query or table tab) to any side, or click the grip to choose one. Positions, sizes and the window size are kept between sessions; **Reset layout** at the bottom restores the defaults.
- **Keyboard shortcuts:** **Shortcuts…** at the bottom lists the commands and changes their keys, including those of the Explorer and the results. A command can have several shortcuts, or none.

## Good to know

- Stopping a query only stops waiting for it. CQL has no way to cancel work on the server.
- `INSERT` and `UPDATE` overwrite whatever has the same key. Tick **Check that rows exist** to guard edits with `IF EXISTS` / `IF NOT EXISTS`.
- Sorting a grid sorts the loaded rows only.
- A query with `ALLOW FILTERING` shows its first matches while it searches on, for up to a minute per page. **Next** becomes available once there is another row, or when that minute is over.
- Some ScyllaDB versions do not allow counters, views or secondary indexes in keyspaces that use tablets. Turn tablets off when creating the keyspace if you need them.
- A decimal or timestamp beyond .NET's range is shown exactly in its own column, but fails to load inside a collection.
- Settings, connections and query history are stored in `%APPDATA%\CQLient` on Windows, `~/Library/Application Support/CQLient` on macOS and `~/.config/CQLient` on Linux. Query history is plain text; statements containing `PASSWORD` are left out.
- Session files are binary (compressed) but not encrypted. Statements containing `PASSWORD` are left out, and so are table filters on a column of that name; everything else is saved as written. **Open session…** also accepts plain JSON, the form `last-session.json` has. They name connections but never hold their settings or passwords. Results and unapplied row changes are not saved. The same goes for the automatically kept last session, `last-session.json` next to the settings.
- Saved passwords are encrypted with Windows DPAPI. On macOS and Linux CQLient asks each time; to add a keychain, implement `ISecretProtector` in `src/CQLient.Core/Storage/Stores.cs`.

## Test

```
dotnet test CQLient.slnx --artifacts-path artifacts/test
```

The tests are split by what they check:

- `CQLient.Core.Tests`: CQL parsing and generation, storage, export and charts, on their own.
- `CQLient.App.Tests`: the interface, headless, against a stand-in for the server (`FakeServer`). No Docker needed.
- `CQLient.Integration.Tests`: what depends on a real server. Every test runs against both Cassandra (`cassandra:5.0`) and ScyllaDB (`scylladb/scylla`), in parallel. Docker must be running: Testcontainers starts the servers on random ports and removes them afterwards. The first run downloads the images.

The separate output folder keeps a running CQLient from locking the files. To run one project, name it instead of the solution, e.g. `dotnet test tests/CQLient.App.Tests`. Set `CQLIENT_SCREENSHOTS` to a folder to keep pictures of the rendered windows.

## Package

```
./publish.sh win-x64 osx-arm64 linux-x64
```

Self-contained builds are written to `artifacts/`. The macOS bundle is unsigned: sign and notarize it on a Mac before distributing it.

## Layout

- `src/CQLient.Core`: connections, schema, CQL parsing and generation, export, chart data. No UI.
- `src/CQLient.App`: Avalonia views and view models.
- `tests`: unit, headless UI and live-server tests.
