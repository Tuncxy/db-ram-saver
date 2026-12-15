# Architecture

One Windows service, one short-lived window process, one shared library.

```
Session 0 (LocalSystem)                         User session
+------------------------------+  CreateProcess  +----------------------------+
| DbRamSaver.Service.exe       |    AsUser       | DbRamSaver.Notify.exe      |
|  Coordinator                 | --------------> |  --group mssql | oracle    |
|   - ClientTracker            |                 |  status window             |
|   - GroupStateMachine / group|   named pipe    |  exits when the window     |
|   - GroupOperations / group  | <-------------> |  closes                    |
|   - StatusWindows            |  "DbRamSaver"   +----------------------------+
|  Providers: mssql, oracle    |  JSON, 1 line
+--------------+---------------+  per message
               |
               v
     Windows service control manager
```

Nothing runs in the user session while no database is starting. When a group enters `Starting`,
`StatusWindows` asks `SessionWindowLauncher` to run the window as the user of each session that has
a client for that group open. A window that cannot be opened is logged and nothing else changes.

## Pieces

| Type | Responsibility |
|---|---|
| `IDatabaseProvider` | Detection, start/stop order and readiness check for one database family |
| `ClientTracker` | Counts running processes that match the configured client applications |
| `GroupStateMachine` | Pure lifecycle logic. Takes events, returns effects (`Start`, `Stop`, ...). No I/O |
| `GroupOperations` | Executes effects against `IServiceManager` and keeps ownership in `state.json` |
| `Coordinator` | Single-threaded loop that connects the above and publishes status |
| `StatusWindows` | Decides when a status window is opened, and in which session |
| `Applier` | The privileged `apply` / `restore` logic for service start types and `ORA_<SID>_AUTOSTART` |
| `PipeServer` / `PipeClient` | IPC between service and status window |

## States

```
                client opens               ready
     Stopped ----------------> Starting -----------> Ready <----+
        ^                         |                   |         | client opens
        |                         | fails twice       | last    |
        |                         v                   | client  |
        |                       Error                 v closes  |
        |                                           Grace ------+
        |                 stopped                     |
        +------------------- Stopping <---------------+  grace period over

     Hold      running, will not be stopped until released
     External  running, but not started by us; never stopped unless taken over
```

## Files

- `config.json`: what is managed. Written only by `apply` (administrator).
- `state.json`: owned services, paused flags, original start types and registry values. Written by the service and by `apply`, under a lock file.
- `logs\`: one file per day, kept 14 days.

All three live in `C:\ProgramData\DbRamSaver`, writable by SYSTEM and Administrators only.

## Trust boundaries

- The service runs as LocalSystem, so it only touches service names that match a provider's allow-list (`ServiceNameRules`). The check runs when a config is validated and again before each start or stop.
- Pipe commands address a group id (`mssql`, `oracle`). A service name cannot be sent over the pipe.
- A service is stopped only if it is recorded as owned, or is a SQL Server companion of an owned engine. If an unmanaged service depends on it and is running, the stop is refused.

## Developing

`detect` and `status` are read-only. To run the whole engine without touching any service:

```powershell
.\src\DbRamSaver.Service\bin\Debug\net48\DbRamSaver.Service.exe --console --dry-run
```

To render the status window in all states, languages and two scales to PNG files:

```powershell
.\src\DbRamSaver.Notify\bin\Debug\net48\DbRamSaver.Notify.exe --preview .\dist\preview
```

The dry run uses its own data directory and pipe name (`DbRamSaver-dry-run`), and simulates starts, stops and readiness. Without administrator rights WMI process events are unavailable and clients are noticed by the 5-second scan instead.
