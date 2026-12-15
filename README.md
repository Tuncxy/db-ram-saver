# DB RAM Saver

If you have SQL Server or Oracle installed, they keep running in the background and use RAM even when you're not using them (Oracle alone takes ~2 GB on my machine). I only need them now and then for school, so I wrote this.

What it does:

- Databases stay stopped when Windows starts.
- Opening SSMS starts SQL Server, opening SQL Developer starts Oracle. A small window shows up while it's starting and turns green when it's ready.
- 3 minutes after you close the app, the database is stopped again.
- Runs as a single Windows service in the background. No tray icon, no settings screen.

![Starting window](docs/screenshot.png)

## Install

Download `DbRamSaver-Setup-x.y.z.exe` from [Releases](../../releases) and run it. Accept the license and pick which databases it should manage. That's it.

The exe isn't signed, so Windows SmartScreen may warn you: **More info → Run anyway**.

To change the selection, run the setup again. To uninstall: **Settings → Apps → DB RAM Saver → Uninstall**. Services go back to the startup type they had before the install.

Requirements: Windows 10 (1903+) / 11, x64. .NET Framework 4.8 comes with Windows.

## Note

Don't use it if your database needs to be up all the time (your own app connects to it, SQL Agent jobs, connections from other machines, servers etc.). It's meant for personal / school use.

It doesn't touch services you started yourself, it only stops the ones it started.

## Config

There's no UI, but you can edit `C:\ProgramData\DbRamSaver\config.json` (as admin):

- `graceMinutes`: how long to wait after the app closes (default 3)
- `language`: `auto`, `tr` or `en`
- `clients`: apps that start a database (e.g. to add DBeaver)

## Problems

Logs are in `C:\ProgramData\DbRamSaver\logs\`. Common cases are in [docs/troubleshooting.md](docs/troubleshooting.md).

If you open an issue, please include:

- output of `"C:\Program Files\DB RAM Saver\DbRamSaver.Service.exe" detect`
- the latest log file
- your Windows and SQL Server / Oracle version

Only SQL Server and Oracle are supported for now. To add another database see [docs/adding-a-database.md](docs/adding-a-database.md).

## Build

Needs .NET SDK 8+ and Inno Setup 6 for the installer.

```powershell
.\build.ps1
```

The setup file ends up in `dist\`.

## License

[MIT](LICENSE)
