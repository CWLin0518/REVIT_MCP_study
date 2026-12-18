---
name: revit-dialog-handler
description: "Detects a Revit dialog that is blocking the current task, reads its title, text and buttons, decides from the task's intent which button continues the work safely, presses it without asking, verifies the dialog closed and resumes the blocked step. Stops and asks the user only for choices that sync with central, change element ownership, discard unsaved work, grant permanent add-in trust, delete geometry, overwrite or upgrade files, touch licenses or credentials, or are ambiguous. Use when a Revit tool call times out while Revit is still running, when a restart cycle reports a dialog left alone, or when a save/close request times out because Revit is busy. 觸發條件：Revit 對話框、視窗卡住、跳出視窗、彈窗擋住、按鈕、自動點選、自動按確定、Revit 沒回應、工具逾時、dialog, popup, modal, blocked, stuck, TaskDialog, click button, Revit not responding, timeout."
user-invocable: true
---

# Revit Dialog Handler (see → decide → click → continue)

Windows only. A modal Revit dialog blocks the Revit API, so every MCP tool call waits until it is
answered. This skill lets the agent answer it from outside through UI Automation and keep working,
asking the user only in the hard-limit cases below. `revit-dev-cycle` (section 3) answers the
startup prompts it knows; this skill is the general version for any task.

## When to use

- A Revit MCP tool call times out, or Revit stops answering, while the Revit process is alive.
- `scripts/revit-dev-cycle.ps1` reports a dialog "left alone" (`dialogs[]` in its JSON report).
- `scripts/revit-control.ps1 -Action prepare-restart` returns HTTP 504 (Revit did not start the
  save request in time: a dialog is open or a command is running).

## Workflow

1. **List.** `.\scripts\revit-dialog.ps1 -List` → JSON array of `ProcessId`, `Handle`, `Title`,
   `Text`, `Buttons` (comma-joined). Empty array → no dialog; the block is something else
   (see `domain/tool-capability-boundary.md` L9 and `revit-dev-cycle` connection recovery).
2. **Decide.** Read Title + Text against what the current task is trying to do. Pick the button
   that lets the task continue without side effects the user did not ask for. If it falls under
   **Hard limits** → stop and ask instead. Otherwise do not ask: state the decision in one line as
   you click, e.g. "Closing the 'Warning' dialog (informational, task does not depend on it)".
3. **Click.** Use an anchored prefix regex of the button name plus a title regex:
   ```powershell
   .\scripts\revit-dialog.ps1 -Click '^\s*(Close|關閉)' -Title 'Warning|警告'
   ```
   - Prefix, not exact match: TaskDialog command links expose "label + description" as one Name,
     and names may carry leading whitespace. Prefer `(?s)^\s*Label`.
   - Make the pattern specific enough to hit exactly one button (`^OK` must not match `OK to all`
     unless intended). Exit 1 + `ok: false` means no match: re-list and fix the regex.
   - DirectUI TaskDialog buttons have no Invoke pattern; the script falls back to a **real mouse
     click** (brings the dialog to front, moves the user's cursor). Mention this if the user is at
     the machine.
4. **Verify.** Re-run `-List`. If the dialog is gone and another one appeared (dialogs often
   chain), go back to step 2. Stop after the list is empty.
5. **Continue.** Retry the blocked step (re-call the MCP tool, rerun the cycle step). Re-anchor
   active view/level/selection per `CLAUDE.md` before dependent edits. When done, tell the user
   which dialogs were answered and with which button.
6. **Recurring dialog.** If the same DialogId keeps appearing (check `dialogId` in
   `%APPDATA%\RevitMCP\dialog-log.jsonl`), you may suggest adding a rule to
   `%APPDATA%\RevitMCP\dialog-rules.json` so Revit answers it internally. Add it **only after the
   user agrees**, and only for answers that would pass the hard limits.

## Hard limits — stop and ask the user, do not click

- Synchronizing with central, relinquishing or changing element ownership/borrowing
  ("Synchronize with central", relinquish options) — unless the user explicitly asked to sync.
- Discarding unsaved work ("Do not save", "Discard", "Don't Save", closing without saving) —
  unless it is confirmed nothing is unsaved (e.g. dev-cycle `restart-result.json` with
  `phase: exiting`, `allClean: true`).
- Permanent trust: never "Always Load". Use "Load Once", and only when the dialog's Location line
  names the repo's own `Addins\<year>\RevitMCP\RevitMCP.dll`; any other unsigned add-in → ask.
- Warning resolutions that delete elements or geometry ("Delete Element(s)", "Remove Link",
  "Unjoin" that loses geometry), file upgrade/overwrite/replace prompts, "Detach from Central",
  saving over a central model.
- License, sign-in, Autodesk account, or any dialog with a password or credential field.
- Ambiguous text, unknown consequences, or no button that is clearly safe for the task.

## Known dialogs

Verified live on Revit 2024 in this repo (2026-12-19):

| Dialog (title) | DialogId | Context | Answer |
|---|---|---|---|
| Security - Unsigned Add-In (Location line ends `Addins\2024\RevitMCP\RevitMCP.dll`) | none — appears before add-ins load, not in `dialog-log.jsonl` | Revit startup after deploying a new RevitMCP.dll | `Load Once`. Buttons: Always Load / Load Once / Do Not Load (DirectUI panes; `-Click` handles them) |
| Local Changes Not Synchronized with Central | `TaskDialog_Local_Changes_Not_Synchronized_With_Central` | Closing a workshared local file that was saved locally | `Close the local file` when the local was saved and the user did not ask to sync. Never `Synchronize with central` unasked. Buttons: Synchronize with central / Close the local file / 取消 |

Generic patterns:

| Pattern | Answer |
|---|---|
| Informational warning with only OK / Close (確定 / 關閉) | Click it |
| "Warning - can be ignored" style dialog the task does not depend on | `Close` / `OK` |
| The plugin's own welcome "RevitMCP Plugin 已載入" | `Close` / `OK` |
| Error dialog whose only safe choice is `Cancel` the failed operation (取消) | Cancel, then report the error and decide how to redo the step |
| Anything offering Delete / Unjoin / Remove / Sync / Discard / Always / Overwrite / Upgrade | Ask (hard limits) |

Traditional Chinese UI: button names may be localized. `確定`, `關閉`, `取消` are common Windows/Revit
labels; `載入一次` (Load Once) and `關閉本機檔案` (Close the local file) appear in the repo's safe rules
but are **unverified** on a live Chinese UI. Write patterns as `(English|中文)` alternations.

## Tools

- `scripts/revit-dialog.ps1` — `-List`; `-Click <regex> [-Title <regex>]`; `-AutoSafe closing|startup`
  (applies the built-in safe rules from `scripts/revit-automation.psm1`; unknown dialogs are left
  and reported, never clicked).
- `scripts/revit-automation.psm1` — `Get-RevitDialogs`, `Invoke-RevitDialogButton`,
  `Invoke-SafeDialogRules` (the rule table the `-AutoSafe` mode uses).
- `scripts/revit-control.ps1` — `-Action status` to tell a dialog block from a connection problem.
- `%APPDATA%\RevitMCP\dialog-log.jsonl` — every Revit dialog the add-in saw: `utc`, `kind`,
  `dialogId`, `message`, `devCycle`, `overrideResult`.
- `%APPDATA%\RevitMCP\dialog-rules.json` — `[{"DialogId":"…","Result":<int>,"When":"devcycle"|"always"}]`;
  answers a DialogId inside Revit (`devcycle` = only during a dev-cycle save/close/restore).
- MCP: `get_active_view` to confirm Revit answers again after the dialog is gone.

## Reference

- Related skill: `revit-dev-cycle` (section 3 Dialogs; restart and connection recovery).
- `MCP/Core/DevCycleService.cs` — `OnDialogBoxShowing` (logging, `dialog-rules.json` override).
- `domain/tool-capability-boundary.md` L9 — MCP failure modes; a modal dialog is one cause of timeouts.
