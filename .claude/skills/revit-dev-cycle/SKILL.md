---
name: revit-dev-cycle
description: "Runs the full add-in development loop without a human at the keyboard: saves every open Revit document (workshared local files are saved locally, never synchronized with central), closes Revit, rebuilds the add-in and MCP server, deploys, reopens the same files, restarts the MCP service and reconnects, handing off to a new terminal session when the MCP tool list changed. Also releases a Revit MCP connection held by another client when tool calls fail to connect. Use after editing C# commands or TypeScript tool definitions mid-task, or when Revit tools return connection errors or HTTP 409. 觸發條件：重新部署、部署後重開、自動部署、存檔關閉 Revit、重啟 Revit、重新連線、釋放連線、連不上 MCP、409、redeploy, restart Revit, dev cycle, reconnect MCP, release connection."
user-invocable: true
---

# Revit Dev Cycle (save → close → deploy → reopen → reconnect)

Windows only. Revit locks `RevitMCP.dll` while it runs, so any C# change needs Revit closed before
deployment. This skill does that loop with scripts so the agent can keep working on its task.

## When to use

| Situation | Sub-workflow |
|---|---|
| You changed anything under `MCP/` (C#) and need it live in Revit | 1. Full cycle |
| You changed `MCP-Server/src` (tool definitions / TS handlers) | 1. Full cycle — it detects the stale tool list and hands off (step 1.4) |
| A Revit tool call fails: not connected, timeout on connect, HTTP 409 | 2. Connection recovery |
| A dialog blocks Revit (commands time out, cycle reports "left alone") | 3. Dialogs |

## Sub-Workflows

### 1. Full cycle

1. **Before starting**, finish or roll back any in-flight Revit edit you started. Tell the user in one
   line that Revit will save all open files and restart.
2. Run the cycle **in the background** (it takes minutes; the foreground tool limit is 10 min):
   ```powershell
   .\scripts\revit-dev-cycle.ps1            # version auto-detected from the running Revit
   .\scripts\revit-dev-cycle.ps1 -Version 2024   # required when Revit is not running
   ```
   Useful switches: `-SkipServerBuild` (C#-only change), `-SkipBuild` (already built),
   `-Force` (proceed when some document cannot be reopened automatically — never-saved, cloud,
   or background documents — **as long as it has no unsaved changes**; those documents are left
   out of the reopen. Force never discards unsaved work. Ask the user first),
   `-NoKill` (never stop the Revit process), `-SpawnAgent never|always`,
   `-ClaudeArgs '--permission-mode','acceptEdits'` (passed to the new session).
3. Read the JSON report: stdout is a single JSON document (progress lines go to stderr); also
   `%APPDATA%\RevitMCP\dev-cycle-report.json`. Exit 0 = done, 3 = done but `reopen.failed` lists
   files that did not reopen, 1 = failed.
   - `ok: false` → report `error` and stop. If it failed after Revit closed (build error), fix and
     rerun: the pending `restart-session.json` is kept, so the same files reopen next time.
   - "Revit cancelled the exit" → something modified a document after it was saved, or someone
     cancelled the close. Revit is untouched; rerun when the model is idle.
   - `closed.problems` non-empty → documents that were skipped. Never use `-Force` on your own.
4. **`mcp.spawnNewSession: true`** → this session's revit-mcp process was stopped because its tool
   list is older than the new build, and a new terminal was opened running
   `claude --resume <this session> --fork-session`. **Stop using Revit in this session.** Tell the user
   the work continues in the new window, then end your turn.
5. Otherwise the existing revit-mcp reconnects by itself (it retries every 5 s). Call
   `get_active_view` to confirm, then continue the task. Re-anchor view/level/selection — IDs from
   before the restart are not guaranteed to be the same objects you were looking at.

### 2. Connection recovery (cannot connect / 409)

1. `.\scripts\revit-control.ps1 -Action status`
   - `reachable: false` + `revitRunning: true` → the MCP service is off in Revit. Ask the user to
     press「MCP 服務 (開/關)」; nothing else can turn it on from outside except a dev cycle.
   - `status.locked: true` and `holder.isSelf: false` → another client holds the exclusive lock.
2. `.\scripts\revit-control.ps1 -Action release` releases it; your revit-mcp takes the lock on its
   next retry (≤ 5 s). Then call `get_active_view`.
3. If the other holder grabs it back (a stale session still reconnecting), use
   `-Action release -KillHolder`, which also stops that holder's revit-mcp node process. It refuses to
   kill this session's own node or any non-revit-mcp process. Tell the user which process
   (`holder.ancestry`) was stopped — it may be another window they still use.
4. `holder.isSelf: true` but your tool calls still fail → your node process is wedged; run a full
   cycle with `-SkipBuild -SkipDeploy -SpawnAgent always`, or ask the user to run `/mcp` →
   revit-mcp → Reconnect.

### 3. Dialogs

Revit dialogs block the API, so the cycle answers the safe ones itself through UI Automation:

| Phase | Dialog | Answer |
|---|---|---|
| startup | Unsigned add-in security prompt **naming RevitMCP** | Load Once (never Always Load — no permanent trust) |
| startup | The plugin's own "RevitMCP Plugin 已載入" (normally suppressed during a restore) | Close |

While closing, exactly one dialog is answered, and only after the add-in confirmed every document
clean right before ExitRevit (`restart-result.json` phase `exiting`/`exit-stalled`, `allClean: true`):

| Phase | Dialog | Answer |
|---|---|---|
| closing | Local Changes Not Synchronized with Central (`TaskDialog_Local_Changes_Not_Synchronized_With_Central`) | Close the local file (keeps the local as saved, no sync) |

The add-in cancels the exit if anything is modified after the clean check, so a "save changes?"
prompt should never appear. If `ExitRevit` is not executed (seen live once), the add-in re-posts it,
then reports `exit-stalled`, and the script closes Revit's main window instead. Any other dialog is
reported. After a successful prepare-restart, wait 90 seconds by default (`-CloseTimeoutSec`).
If Revit is still running, force-stop only the same PID with the clean confirmation above.
Use the default unless the user requests a different timeout or explicitly requests `-NoKill`.
For dialogs outside these rules use the `revit-dialog-handler` skill.

Anything else is **left alone and reported** (`dialogs[]` with title, text and buttons). Then:

1. `.\scripts\revit-dialog.ps1 -List` to see what is open.
2. Decide from the text whether one button is clearly safe and matches what the user asked for.
   If so, `.\scripts\revit-dialog.ps1 -Click '^Close$' -Title 'Warning'`. If the choice discards
   work, changes central-model ownership, or you are unsure — ask the user.
3. A Revit DialogId that recurs can be answered from inside Revit: see the `dialogId` in
   `%APPDATA%\RevitMCP\dialog-log.jsonl` and add it to `%APPDATA%\RevitMCP\dialog-rules.json`
   (`[{"DialogId":"…","Result":<button id>,"When":"devcycle"}]`) — only with the user's agreement.

## Rules

- `/mcp` is an interactive Claude Code command; no script can run it. The new-session handoff in 1.4
  is the replacement.
- Workshared files: the cycle saves the **local** file only and reopens that local file. It refuses
  to save a central model opened directly — never work around that.
- Never start the cycle while the user is editing in Revit by hand without telling them first.
- Do not send raw JSON to `ws://localhost:8964`. The control endpoint is the only out-of-band path;
  it runs no modeling commands, but `prepare-restart` saves documents and closes Revit.

## Tools

- `scripts/revit-dev-cycle.ps1` — orchestrator.
- `scripts/revit-control.ps1` — `status`, `release [-KillHolder]`, `prepare-restart [-NoExit] [-Force]`.
- `scripts/revit-dialog.ps1` — `-List`, `-Click <regex> [-Title <regex>]`, `-AutoSafe closing|startup`.
- MCP: `get_active_view` to confirm the reconnection.

## Reference

- Add-in side: `MCP/Core/ControlEndpoint.cs` (`/control/status|release|prepare-restart`, token in
  `%APPDATA%\RevitMCP\control.token`, Origin rejected), `MCP/Core/DevCycleService.cs` (save,
  `restart-session.json`, ExitRevit, restore + silent service start, dialog log/rules).
- Files under `%APPDATA%\RevitMCP\`: `restart-session.json` (pending), `restart-session.consumed.json`,
  `restart-result.json`, `dialog-log.jsonl`, `dev-cycle.log`, `dev-cycle-report.json`.
- Related skills: `build-revit`, `deploy-addon`.
