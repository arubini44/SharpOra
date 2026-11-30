# SharpOra

SharpOra is a fully managed **thin ADO.NET driver for Oracle Database**, written in C#.

It speaks the Oracle Net (TNS/TTC) wire protocol directly over a socket. You do not need Oracle Client, native libraries or ODP.NET.

- **Standard ADO.NET.** Use it with plain `DbConnection`/`DbCommand`/`DbDataReader` code, with Dapper, and through `DbDataSource`/`DbProviderFactory`.
- **Native AOT and trimming.** No reflection and no dynamic code. The library is built with `IsAotCompatible=true` and produces no trim/AOT warnings.
- **Async first.** Socket I/O is really asynchronous and accepts a `CancellationToken`. Sync methods do not block on async code.
- **No dependencies.** It uses only the .NET base class library.

> **Status: early development (0.1.0, pre-release).** The API and behaviour may still change, and the package has not been published to NuGet yet. Read [Limitations](#limitations) before using it with real data.

## Requirements

- .NET 10 or .NET 11.
- Oracle Database 12.1 or later. It is tested against 12c 12.1.0.1 and Oracle Database Free (23ai/26ai).
- An account with an `11G` or `12C` password verifier. Accounts that have only a `10G` verifier cannot log in.
- A plain TCP connection. Native Network Encryption (NNE) and TLS (TCPS) are not supported yet.

## Quick start

```csharp
using SharpOra;

await using var connection = new SharpOraConnection(
    "Data Source=dbhost:1521/ORCLPDB1;User Id=scott;Password=...");
await connection.OpenAsync();

await using var cmd = connection.CreateCommand();
cmd.CommandText = "select employee_id, last_name, hire_date from employees where department_id = :dept";
cmd.Parameters.Add("dept", 50);

await using var reader = await cmd.ExecuteReaderAsync();
while (await reader.ReadAsync())
    Console.WriteLine($"{reader.GetInt32(0)} {reader.GetString(1)} {reader.GetDateTime(2):d}");
```

With Dapper:

```csharp
var rows = await connection.QueryAsync<Employee>(
    "select employee_id as Id, last_name as Name from employees where department_id = :dept",
    new { dept = 50 });
```

PL/SQL with an output parameter:

```csharp
cmd.CommandText = "begin :result := my_pkg.do_work(:input); end;";
cmd.Parameters.Add("input", "hello");
cmd.Parameters.Add(new SharpOraParameter("result", SharpOraDbType.Varchar2)
{
    Direction = ParameterDirection.Output,
    Size = 4000,
});
await cmd.ExecuteNonQueryAsync();
var result = (string?)cmd.Parameters["result"].Value;
```

[samples/SharpOra.Sample](samples/SharpOra.Sample/Program.cs) has a complete console app: connect, query, PL/SQL and a CLOB round trip.

## Connection strings

SharpOra accepts the usual ODP.NET keywords:

| Keyword | Meaning |
|---|---|
| `Data Source` | EZConnect (`host[:port]/service_name`) or a full connect descriptor, e.g. `(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=dbhost)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=ORCLPDB1)))` |
| `User Id`, `Password` | Credentials |
| `Pooling` | Turns connection pooling on or off (default `true`) |
| `Min Pool Size`, `Max Pool Size` | Pool size limits |
| `Connection Timeout` | Seconds to wait when opening a connection |
| `Connection Lifetime`, `Connection Idle Timeout` | When pooled connections are retired |
| `Statement Cache Size` | Number of parsed statements cached per connection |
| `Validate Connection` | Pings a pooled connection before handing it out |
| `DBA Privilege` | `SYSDBA` / `SYSOPER` logins |
| `Persist Security Info` | Whether `ConnectionString` still contains the password after the connection is opened |

`SharpOraConnectionStringBuilder` builds and parses these strings. SharpOra does not read `tnsnames.ora` yet. Passwords never appear in exception messages, logs or `ToString()` output.

## Type mapping

| Oracle | .NET (`GetValue`) | Also available |
|---|---|---|
| `NUMBER`, `FLOAT` | `decimal` | `int`, `long`, `short`, `byte`, `double`, `bool` through typed getters and `GetFieldValue<T>`. Overflow throws an exception. |
| `BINARY_FLOAT`, `BINARY_DOUBLE` | `float`, `double` | |
| `VARCHAR2`, `CHAR`, `NVARCHAR2`, `NCHAR`, `LONG` | `string` | |
| `DATE` | `DateTime` | `DateOnly` |
| `TIMESTAMP` | `DateTime` | |
| `TIMESTAMP WITH (LOCAL) TIME ZONE` | `DateTimeOffset` | |
| `INTERVAL DAY TO SECOND` | `TimeSpan` | |
| `RAW`, `LONG RAW`, `BLOB` | `byte[]` | `GetStream` |
| `CLOB`, `NCLOB` | `string` | `GetTextReader` |
| `ROWID`, `UROWID` | `string` | |
| `REF CURSOR` (output parameter) | `SharpOraDataReader` | |

Parameters bind by name (`:name`) by default. Set `SharpOraCommand.BindByName = false` to bind by position, as ODP.NET does by default: the n-th parameter fills the n-th placeholder and the parameter names are ignored. In SQL every occurrence of a placeholder is a separate position (`:a ... :a` takes two parameters); in PL/SQL a repeated name is one position. LOB parameters of any size are sent as temporary LOBs, so the 32 KB `VARCHAR2`/`RAW` limit does not apply to them.

## Features

- Connect and authenticate with O5LOGON using 11G and 12C verifiers. Connect redirects are followed.
- Queries with array fetch (`FetchSize`), column metadata and a minimal `GetSchemaTable`.
- DML with affected row counts, `ExecuteScalar`, and transactions. Outside a transaction, statements autocommit, as in ODP.NET.
- PL/SQL anonymous blocks and stored procedures, including `OUT`/`IN OUT` parameters and `REF CURSOR` outputs.
- Oracle errors are raised as `SharpOraException`. `Number` holds the ORA code, and the error offset is included when the server sends one.
- CLOB/BLOB reads and writes of any size.
- Connection pool, statement cache, `CommandTimeout`, and `Cancel()`/`CancellationToken`, which interrupt the running call with ORA-01013. Servers on Linux/Unix notice the interrupt immediately only through an out-of-band break (TCP urgent data). SharpOra uses one when the client is not on Windows and the server allows it, as python-oracledb does. Otherwise the call is interrupted when it completes.

## Limitations

These are not supported yet:

- TLS (TCPS), wallets, Native Network Encryption, `tnsnames.ora`.
- Kerberos, RADIUS and OS authentication.
- Array binding, implicit results, batching, and the JSON and VECTOR types.
- Object types/UDTs, collections, XMLType, Advanced Queuing, DRCP, sharding, Application Continuity.
- An Entity Framework Core provider.
- Servers older than 12.1 and accounts with only a 10G verifier.

The client character set is AL32UTF8, and the server converts character data to it.

## Building and testing

```powershell
dotnet build
dotnet test --project tests/SharpOra.Tests            # unit tests, no database needed
```

Integration tests read their connection strings from environment variables. When a variable is not set, the tests for that target are skipped:

| Variable | Target |
|---|---|
| `SHARPORA_TEST_CONNECTION` | Oracle Database 12.1 (11G verifier) |
| `SHARPORA_TEST_CONNECTION_FREE` | Oracle Database Free, e.g. [`gvenzl/oracle-free`](https://hub.docker.com/r/gvenzl/oracle-free) (12C verifier) |

```powershell
$env:SHARPORA_TEST_CONNECTION_FREE = "Data Source=localhost:1521/FREEPDB1;User Id=test;Password=..."
dotnet test --project tests/SharpOra.IntegrationTests
```

The integration tests create and drop their own objects, all prefixed with `SHO_`. Never point them at a production database.

The integration suite also runs differential tests. They execute the same SQL with SharpOra and with ODP.NET (`Oracle.ManagedDataAccess.Core`) against the same database and check that both return identical values. ODP.NET and Dapper are referenced only by the test projects, never by the library.

## Acknowledgements

The Oracle wire protocol is not publicly documented. SharpOra ports its protocol behaviour from these open-source drivers:

- [python-oracledb](https://github.com/oracle/python-oracledb) (thin mode) by Oracle, the primary reference, dual-licensed under UPL-1.0 and Apache-2.0.
- [go-ora](https://github.com/sijms/go-ora) by Samy Sultan, a secondary reference, MIT-licensed.

[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) contains their copyright and license notices. SharpOra is not affiliated with or endorsed by Oracle. Oracle is a registered trademark of Oracle and/or its affiliates.

## License

SharpOra is licensed under the [Apache License 2.0](LICENSE.md).
