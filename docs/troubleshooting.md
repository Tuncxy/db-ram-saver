# Troubleshooting

Logs: `C:\ProgramData\DbRamSaver\logs\`. Current state:

```powershell
& "C:\Program Files\DB RAM Saver\DbRamSaver.Service.exe" status
```

### The database does not start when I open SSMS / SQL Developer
- Is the `DbRamSaver` service running? Check `services.msc`, or run the `status` command above.
- Is the database ticked in setup? Run the setup file again to see and change the selection.
- Is the application listed and enabled under `clients` in `config.json`?
- If you stopped the database yourself while the application was open, it is not started again until you close and reopen the application.

### I want to control a database by hand
`DbRamSaver.Service.exe` accepts these commands, followed by `mssql` or `oracle`:

- `start`, `stop`: start or stop it now. If started this way with no client open, it stays up until you stop it or a client has been opened and closed.
- `hold`, `unhold`: keep it running until released or until Windows restarts
- `pause`, `resume`: turn automatic start and stop off or on; a pause survives a restart
- `takeover`: manage a database that is **Running externally**

### The database starts but no window appears
The window is only shown while a database is starting; if it was already running there is nothing to show. Otherwise search the log for `no status window`: the line has the reason.

### The database never stops
- State **Running externally**: it was not started by DB RAM Saver (for example it was already running when you installed, or Fast Startup brought it back). Stop it once in `services.msc`, or run the setup file again with the application closed (setup stops the selected databases), or run `DbRamSaver.Service.exe takeover mssql` (or `oracle`), or restart the computer with *Restart*.
- A client process may still be alive in the background. Check Task Manager for `Ssms.exe`, `sqldeveloper64W.exe` or a `javaw.exe` belonging to SQL Developer.
- With several instances of one product, if one of them was already running externally the group is shown as external and the other instances are not started automatically. Stop them all once, then open the client again.

### The window turns orange ("readiness could not be verified")
The Windows service is running but the ready signal was not seen within 4 minutes. Often you can connect anyway.

- **Oracle**: check that `ORA_<SID>_AUTOSTART` is `TRUE` under `HKLM\SOFTWARE\ORACLE\KEY_<home>`, look at `alert_<SID>.log`, and run `lsnrctl status`. If the instance is not listed as `READY`, `alter system register;` as SYSDBA usually fixes it. DB RAM Saver tries this once, but the service account may not be allowed to connect as SYSDBA.
- **SQL Server**: look for event 17126 in Event Viewer → Application, and at the SQL Server `ERRORLOG`.

### The window turns red
The service failed to start twice. The log has the Windows error. Try starting it in `services.msc`; if that fails too, the problem is in the database installation itself.

### "the service '...' depends on it and is running"
Another Windows service depends on the database service and is running. DB RAM Saver does not stop services it does not manage, so it leaves the database up. Stop that service yourself or do not manage this database.

### Start types keep changing back to Automatic
Another tool, script or scheduled task is changing them; the log contains `expected Manual`. Remove the other automation, then run the setup file again.

### I uninstalled and was told some settings could not be restored
`C:\ProgramData\DbRamSaver\state.json` is kept in that case. Its `originals` list contains each service and its original start type, and `registryOriginals` the original `ORA_<SID>_AUTOSTART` values; set them back and delete the folder.
