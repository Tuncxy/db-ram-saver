# Adding a database or a client

## A new client application

No code is needed. Add an entry to `clients` in `C:\ProgramData\DbRamSaver\config.json` (as administrator) with the process name(s) and the databases it should start.

To ship it as a built-in, add an entry to `ClientDefinition.BuiltIn()` in `src/DbRamSaver.Core/Config.cs`:

```csharp
new ClientDefinition
{
    Id = "dbeaver",
    DisplayName = "DBeaver",
    ProcessNames = new List<string> { "dbeaver.exe" },
    Targets = new List<string> { "mssql", "oracle" }
}
```

- `CommandLineContains`: count the process only if its command line contains this text.
- `JavaCommandLineContains`: additionally count `java.exe` / `javaw.exe` processes whose command line contains this text.

Optionally teach `ClientInstallDetector` where the application is usually installed. It only affects the "found" label.

## A new database family (e.g. PostgreSQL)

1. **Implement `IDatabaseProvider`** in `src/DbRamSaver.Core/Providers/`.
   - `Detect()` must be read-only. Return one `DbInstance` per instance, with `Services` in start order.
   - `GetStartOrder` / `GetStopOrder` return service names.
   - `WaitUntilReadyAsync` must return `ReadinessResult.Unverified(...)` on timeout instead of throwing. "Service is Running" is usually not enough; look for a log line or try a connection.
   - `CheckPrerequisites` returns warning codes such as `SomethingWrong:instance`.
2. **Extend `ServiceNameRules`** with the provider id and a strict, anchored pattern for its service names. This is the allow-list that keeps the LocalSystem service away from unrelated services; keep it as narrow as possible and add test cases for names that must be rejected.
3. **Register it** in `Providers.Create`.
4. **Listeners or other shared services**: `GroupOperations` treats Oracle listeners specially (they do not count as "the database is running" and stay up while another database uses them). Generalize that if the new family has something similar.
5. **UI**: new progress keys need `Progress_*` strings in both `Strings.resx` and `Strings.tr.resx` of `DbRamSaver.Notify`. Run `DbRamSaver.Notify.exe --preview <folder>` to check that they fit.
6. **Tests**: detection with `FakeRegistry` / `FakeServiceManager`, parsers with sample output, readiness with fakes. No test may touch real services.
7. **Try it** with `--console --dry-run` before installing anything.
