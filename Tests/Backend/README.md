# Steam backend regression checks

The test program runs the backend sources with C# 7.3 on .NET 8. The HTTP
handler serves synthetic reports and the database adapter records the AQL
parameters in memory. It does not open a network connection or require keys.

From the repository root, point the test project at the directory containing
the server framework assemblies for Unisave 0.12.0, including its UnityEngine.dll.

```sh
dotnet run --project Tests/Backend/SteamBackendTests.csproj -p:UnisaveFrameworkDir=/path/to/framework
```

## Reading stored orders

New authorizations use `authorized`. Existing records may contain `auhorized`.
The entity exposes the canonical spelling in `State` and `StateBeforeException`.
Reading an order preserves its stored values. Database filters run before
deserialization, so include both spellings in support queries.

```aql
FOR tx IN steam_microtransactions
    FILTER tx.State IN ["authorized", "auhorized"]
        OR tx.StateBeforeException IN ["authorized", "auhorized"]
    RETURN { id: tx._id, state: tx.State, beforeException: tx.StateBeforeException }
```

This query is for inspection. A previous authorization alone does not establish
whether a product was delivered.

## Repeated report pages

The job requests up to 1,000 records and reuses the latest UTC second.
It ignores exact repeats at the boundary, including reordered responses.
A new order or changed item in that second is processed. A page with no new
rows ends the scan. Three consecutive changing pages without time progress also
stop the scan with a log message. The next scheduled run starts from the
configured lookback window. If Steam keeps returning the same full second,
inspect the report before assuming reconciliation beyond that point is complete.
