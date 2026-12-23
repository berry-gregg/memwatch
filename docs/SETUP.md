# Setup and privacy

The installer offers starting with Windows, the daily report and automatic restart as checkboxes. The commands below are for source builds.

## Start with Windows
Right-click the tray icon and tick **Start with Windows**.

## Optional scheduled tasks
No administrator rights needed. Run from the repo folder:
```powershell
# Restarts the tray app if it stops, and alerts on low memory
powershell -ExecutionPolicy Bypass -File .\install-memwatch.ps1

# Writes a daily Markdown report at 21:00
powershell -ExecutionPolicy Bypass -File .\install-digest.ps1
```
To also log alerts to the Windows event log, run this once as administrator:
```powershell
New-EventLog -LogName Application -Source MemWatch
```

## Privacy
Everything stays on your machine by default. `status.json`, `history/` and `digests/` contain app names, project folder names and branch names, and `status.json` also has full working directories. They are git-ignored. Review them before sharing.

`digest.ps1 -Llm` is off by default. It sends the day's statistics, **including those names**, to Google (`GEMINI_API_KEY`) or OpenAI (`OPENAI_API_KEY`).

To label agents, MemWatch reads the command line and working directory of your own agent processes.

## Good to know
- **End** and **Quit** force-close processes after a confirming second click. Unsaved work in them is lost.
- Memory figures are private (reserved) bytes, so they are higher than Task Manager's default column.

## Uninstall
If you used the installer, uninstall MemWatch from Windows Settings. This also deletes its logs and reports.

For a source build:
```powershell
powershell -ExecutionPolicy Bypass -File .\cli\install-cli.ps1 -Remove
powershell -ExecutionPolicy Bypass -File .\install-digest.ps1 -Remove
powershell -ExecutionPolicy Bypass -File .\install-skill.ps1 -Remove
Unregister-ScheduledTask -TaskName MemWatch -Confirm:$false
```
Untick **Start with Windows**, quit from the tray menu, then delete the folder.
