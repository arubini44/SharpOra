# AGENTS.md

Guidance for coding agents (and human contributors) working on this repository.

## What this is

**SharpOra** is an open-source, fully managed **thin ADO.NET driver for Oracle Database**, written in C#. It speaks the Oracle Net (TNS) / TTC wire protocol directly over a socket: no Oracle Client, no native libraries, no ODP.NET. It is a general-purpose library for the .NET community; never add application-specific code to it.

Goals, in priority order:

1. **Correctness.** Values read and written must be bit-for-bit what Oracle stores (NUMBER, DATE/TIMESTAMP, character sets, LOBs). A wrong value is worse than an exception.
2. **Standard ADO.NET.** Works with plain `DbConnection`/`DbCommand`/`DbDataReader` code, with Dapper, and later with EF Core providers that build on ADO.NET.
3. **Trimming and Native AOT.** No reflection, no `Reflection.Emit`, no dynamic code. The library builds with `IsAotCompatible=true` and zero IL warnings.
4. **Async first.** Real asynchronous socket I/O with `CancellationToken` support. Sync methods are allowed but must not block on async code (`.Result`/`.Wait()`).
5. **Small and dependency-free.** BCL only (`System.Security.Cryptography` for authentication). No third-party runtime dependencies.

## Status

Version 0.2.0, early development, published on NuGet. Milestones 1–6 below are implemented; milestone 7 is in progress (Dapper tests and `SharpOraDataSource` exist; AOT smoke test runs in CI; package icon missing). See the README for the supported feature set and known limitations.

## Repository layout

```
SharpOra.slnx
Directory.Build.props          # common settings: nullable, warnings as errors, analyzers, artifacts output
Directory.Packages.props       # central package management: versions only here
global.json                    # test runner: Microsoft.Testing.Platform
.editorconfig                  # formatting and code style
.github/workflows/             # ci.yml, integration.yml, release.yml
src/SharpOra/                  # the library (NuGet package "SharpOra")
  Internal/                    # session, pool, statements, cursors, LOBs, value decoding
  Internal/Protocol/           # transport, buffers, capabilities, auth crypto, TNS constants
  Internal/Protocol/Messages/  # TTC messages (connect, auth, execute/fetch, LOB ops)
  Internal/Protocol/Codecs/    # NUMBER, DATE/TIMESTAMP, ROWID
tests/SharpOra.Tests/          # unit tests, no database (codecs, and the whole driver against the fake server)
tests/SharpOra.FakeServer/     # minimal in-process Oracle server used by unit tests and benchmarks
tests/SharpOra.IntegrationTests/  # real database; differential tests vs ODP.NET; Dapper
benchmarks/SharpOra.Benchmarks/   # client-side cost of the driver, against the fake server
samples/SharpOra.Sample/       # console app: connect, query, PL/SQL, LOB round trip
```

Build output goes to `./artifacts` (`UseArtifactsOutput`).

## Build and test

```powershell
dotnet build
dotnet test --project tests/SharpOra.Tests                 # unit tests
dotnet test --project tests/SharpOra.IntegrationTests      # needs the env vars below
dotnet publish samples/SharpOra.Sample -r win-x64 -p:PublishAot=true   # AOT check
dotnet run -c Release --project benchmarks/SharpOra.Benchmarks [filter]   # before and after a performance change
```

- Library targets: `net10.0;net11.0`. Keep both; the .NET 11 SDK builds both.
- Warnings are errors. Fix the cause; do not suppress analyzer or trim/AOT warnings without a comment explaining why the code is safe.
- Before finishing a change: build in Release, run the unit tests on both target frameworks, and run the integration tests if you touched protocol, codecs or ADO.NET behaviour and a database is available.

### CI (GitHub Actions)

- `ci.yml`: build and unit tests on Ubuntu and Windows, Native AOT publish and run of the sample, `dotnet pack`.
- `integration.yml`: integration tests against `gvenzl/oracle-free` in Docker, with per-run throwaway credentials. The 12.1 target is not available in CI: run it locally.
- `release.yml`: on a `v*` tag, builds, tests, packs with the tag as version, pushes to NuGet with trusted publishing (OIDC; `NUGET_USER` secret in the `nuget` environment) and creates a GitHub release.

## Reference implementations

The protocol is not publicly documented. Port behaviour from existing open-source thin drivers; **never invent packet layouts**.

- **python-oracledb, thin mode** (primary): https://github.com/oracle/python-oracledb, mainly `src/oracledb/impl/thin/` (protocol, packets, messages, capabilities, crypto, pool) and `src/oracledb/impl/base/` (buffers, NUMBER/date codecs). Current port base: **26.3.0b1, commit `78fd1cb`**.
- **go-ora** (secondary): https://github.com/sijms/go-ora (`v2/`). Use it when python-oracledb lacks something (e.g. NNE, older servers) or to cross-check a detail.
- **Oracle documentation** for semantics (type ranges, error codes, connect descriptors, EZConnect), not for wire formats.

Verify file and module names upstream before relying on them; they move between releases. Every file with ported logic starts with a comment naming the upstream project, version and commit, e.g. `// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb) src/oracledb/impl/thin/messages/auth.pyx`. When you port from a newer upstream version, update that comment and `THIRD-PARTY-NOTICES.md`.

### Licensing

- SharpOra is **Apache-2.0** (`LICENSE.md`).
- python-oracledb is UPL-1.0 / Apache-2.0; go-ora is MIT. Ported code is a derivative work: their notices stay in `THIRD-PARTY-NOTICES.md` (packed into the NuGet package) and are credited in the README.
- Never copy code from proprietary sources (decompiled ODP.NET, Oracle JDBC jars, etc.). Do not decompile `Oracle.ManagedDataAccess` even though tests reference it.

## Target databases

- **Oracle Database 12c 12.1.0.1** (Windows x64): accounts with `10G 11G` verifiers, no NNE (TCP adapter only). Everything must work against it.
- **Oracle Database Free** (`gvenzl/oracle-free`): 12C verifier and newer protocol capabilities.
- Minimum server version: 12.1. Older servers and 10G-only verifiers are out of scope.

Integration tests read connection strings only from environment variables and skip a target whose variable is unset:

| Variable | Target |
|---|---|
| `SHARPORA_TEST_CONNECTION` | Oracle 12.1 (11G verifier) |
| `SHARPORA_TEST_CONNECTION_FREE` | Oracle Database Free (12C verifier) |

The test user needs `EXECUTE` on `DBMS_LOCK`, `SELECT` on `V_$SESSION` and `V_$OPEN_CURSOR`, and `ALTER SYSTEM` for the timeout, cursor-leak and killed-session tests (otherwise those tests fail or skip).

## Public API

ADO.NET base classes, naming as in other managed providers (e.g. Npgsql):

| Type | Base class |
|---|---|
| `SharpOraConnection` | `DbConnection` |
| `SharpOraCommand` | `DbCommand` |
| `SharpOraParameter`, `SharpOraParameterCollection` | `DbParameter`, `DbParameterCollection` |
| `SharpOraDataReader` | `DbDataReader` |
| `SharpOraTransaction` | `DbTransaction` |
| `SharpOraConnectionStringBuilder` | `DbConnectionStringBuilder` |
| `SharpOraFactory` | `DbProviderFactory` (singleton `Instance`) |
| `SharpOraDataSource` | `DbDataSource` |
| `SharpOraDataAdapter` | `DbDataAdapter` |
| `SharpOraException` | `DbException` (`Number` = ORA code, message, error offset when available) |
| `SharpOraDbType` | enum for `SharpOraParameter.SharpOraDbType` |

Rules:

- Namespace `SharpOra` for the public API; protocol code is `internal` in `SharpOra.Internal.*`.
- Bind by name (`:name`) is the default.
- Connection strings accept the familiar ODP.NET keywords (`Data Source`, `User Id`, `Password`, `Pooling`, `Min/Max Pool Size`, `Connection Timeout`, `Statement Cache Size`, ...). `Data Source` accepts EZConnect and full connect descriptors.
- **Passwords never appear** in exceptions, logs or `ToString()` output.
- Public members have XML documentation (`GenerateDocumentationFile` makes missing docs a build error). Error messages are in English.
- Public API changes are breaking for users: keep them deliberate and mention them in the PR description.

## Type mapping (minimum)

| Oracle | .NET (default `GetValue`) | Also supported |
|---|---|---|
| `NUMBER` / `FLOAT` | `decimal` | `int`, `long`, `double`, `short`, `byte`, `bool` via typed getters and `GetFieldValue<T>`; overflow throws |
| `BINARY_FLOAT` / `BINARY_DOUBLE` | `float` / `double` | |
| `VARCHAR2`, `CHAR`, `NVARCHAR2`, `NCHAR`, `LONG` | `string` | |
| `DATE` | `DateTime` | `DateOnly` |
| `TIMESTAMP` | `DateTime` | |
| `TIMESTAMP WITH (LOCAL) TIME ZONE` | `DateTimeOffset` | |
| `INTERVAL DAY TO SECOND` | `TimeSpan` | |
| `RAW`, `LONG RAW`, `BLOB` | `byte[]` | `Stream` via `GetStream` |
| `CLOB`, `NCLOB` | `string` | `TextReader` via `GetTextReader` |
| `ROWID`/`UROWID` | `string` | |
| `REF CURSOR` (output parameter) | `SharpOraDataReader` | |

Character sets: the client uses AL32UTF8 and the server converts character data. National types use AL16UTF16. Fail clearly on anything that cannot be decoded correctly instead of returning wrong text.

## Milestones

1. Connect and authenticate (TNS connect/accept with redirect/resend, negotiation, O5LOGON 11G/12C, `Open/OpenAsync/Close`, `ServerVersion`, ping). **Done.**
2. Queries (array fetch, column metadata, minimal `GetSchemaTable`, core type decoding, NULLs, multi-round-trip fetch). **Done.**
3. Binds and DML (all types in the table, affected rows, `ExecuteScalar`, transactions with ODP.NET-style autocommit, `FOR UPDATE SKIP LOCKED`). **Done.**
4. PL/SQL (anonymous blocks, procedures, OUT/IN OUT, REF CURSOR outputs, error mapping). **Done.**
5. LOBs of any size (temporary LOBs for large binds, chunked reads/writes). **Done.**
6. Pooling and robustness (pool limits and idle timeout, statement cache, `CommandTimeout`, cancellation via break/reset, broken-connection detection, `ClearPool`). **Done.**
7. Ecosystem (Dapper suite, `DbDataSource` examples, AOT sample, NuGet packaging with Source Link, symbols, README, icon). **In progress.**

Done after milestone 6: array binding (`ArrayBindCount`, input binds of DML only), implicit results (`NextResult`), `CommandBehavior.SchemaOnly`, several open readers per connection, savepoints, tnsnames.ora, `SharpOraDataAdapter`.

Later / optional: TLS (TCPS) and wallets, NNE (port from go-ora), batching (`DbBatch`), JSON and VECTOR, statement pipelining, streaming LOBs without buffering them.

**Out of scope until explicitly decided:** Kerberos/RADIUS/OS authentication, Advanced Queuing, object types/UDTs and collections, XMLType, DRCP, sharding, Application Continuity, EF Core provider, servers before 12.1, 10G-only verifiers.

## Testing rules

- **Differential tests are the main safety net:** run the same SQL through SharpOra and ODP.NET against the same database and assert identical values and types. Cover edge cases: NUMBER extremes (max precision, negatives, tiny/huge exponents, `-0`, integers beyond `long`), dates before 1900 and around DST changes, multi-byte characters, `''` vs NULL, CLOB/BLOB around chunk boundaries.
- Every encoder/decoder has unit tests with byte vectors taken from the reference implementations' tests or captured from real traffic.
- A bug fix comes with a test that fails without the fix.
- `SharpOra.FakeServer` tests the driver's state machine: cancellation, timeouts, lost connections, responses split at any point, cursors given back. It was written from the same reference as the driver, so it cannot prove a packet layout right: anything that changes what is sent still needs the integration tests. Its base class asserts that the server saw no protocol violation; keep it that way.
- Integration tests create their own objects with the `SHO_` prefix (`TestDb.UniqueName`) and drop them afterwards. Never point them at a production database.
- `Oracle.ManagedDataAccess.Core` and Dapper are referenced **only** by test projects, never by the library.
- To debug the protocol, compare Wireshark captures of SharpOra and python-oracledb running the same statement. Never commit captures.

## Session state rules

These invariants live in `OracleSession` and are easy to break:

- An *operation* (`BeginOperation`) is what the application sees; it makes zero or more *calls* (round trips). A break is sent only while a call is in progress. Sent at any other time, the server would apply it to the next call, which may belong to another user of the pool.
- A request is serialized completely before anything is sent. If a value cannot be converted, the request is dropped (`WriteBuffer.Abandon`) and the connection stays usable.
- An error found while *reading* a response must not be thrown in the middle of it: store it (`Message.ValueError`) and raise it once the response has been read. Any exception thrown while reading marks the session as broken.
- Any number of cursors can be open, but calls take turns. A reader belongs to the session it was created on: cursor numbers are reused, so on any other session it would return somebody else's rows.
- Temporary LOBs live on the server until the client frees them, and freeing one too early breaks later rows (ORA-22922). The LOBs of parameters (`BoundLobs`) live until the last cursor of the command is closed; the ones in fetched rows are freed by `RowBuffer`.
- A break that is not answered within `BreakResponseTimeout` closes the connection. Nobody waits forever.

## Coding conventions

- C# 15, nullable enabled, implicit usings, file-scoped namespaces, 4-space indentation, LF line endings, UTF-8 without BOM (see `.editorconfig`).
- Private fields `_camelCase`; constants `PascalCase`.
- Library code: `ConfigureAwait(false)` on every await, no `async void`, no sync-over-async.
- Performance: `Span<T>`/`Memory<T>`, `ArrayPool<byte>` for packet buffers, avoid per-row allocations where practical. Correctness first, then measure.
- Keep the protocol layer (packets, messages, codecs) independent from ADO.NET types so it can be unit-tested without a socket.
- Comments explain *why* (protocol quirks, server-version differences) and cite the reference file when behaviour was ported.
- Package versions only in `Directory.Packages.props`; do not add `Version=` to `PackageReference`.

## Git and security

- Commit messages in English, imperative mood, short subject line.
- Never commit secrets: hosts, users, passwords, connection strings, `.env` files, packet captures, `launchSettings.json` with real values.
- Connection settings in tests, samples and CI come only from environment variables (CI generates throwaway credentials per run).

## Environment notes

- Main development happens on Windows 11 with PowerShell; CI also builds and tests on Linux. Do not use Windows-only APIs in the library.
- The .NET 11 SDK is the build SDK; .NET 10 and 11 runtimes are needed to run tests on both targets.
- Native AOT publish on Windows needs the Visual Studio C++ build tools; on Linux, clang.
