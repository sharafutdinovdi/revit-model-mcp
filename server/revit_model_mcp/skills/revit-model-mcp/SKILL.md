---
name: revit-model-mcp
description: Work safely with a live Revit model through the Model MCP server. Use when reading, auditing, editing, exporting or installing packs in Revit via revit_* tools.
---

# Model MCP for Revit

Use these rules whenever you call the `revit_*` tools.

## Read first

1. Call `revit_document_info` to confirm the model, Revit version, levels and worksets.
2. Get an overview with `revit_model_snapshot` and `revit_model_health`.
3. Narrow down with `revit_query_elements`, then count or group with `revit_aggregate_elements`.
4. Check `skipped`, `skippedCount`, `truncated` and paging fields in every read result.
   A non-empty skipped list means the evidence is incomplete; do not report a full pass.
5. Do not guess ids, names or parameters. Read them from the model.

## Respect read-only mode and confirmations

- The workstation read-only lock refuses actions. Do not turn it off unless the user asks and confirms.
- Save, sync, close with changes, export and link removal need a `confirm_token`.
  Show the user what the action will do, then repeat the call with the token.
- A token is bound to the exact request, including `dry_run`. A preview token cannot authorize a commit.
- Before any destructive or wide change (delete, move, parameter updates, type changes), run it with `dry_run: true`
  and review the reported count and `skipped` entries first.

## Batch edits

- Group related edits into one `revit_run_actions` call: the batch has one named Undo entry and rolls back on its first failure.
- Use `revit_undo_last` only when the entry is still the latest in Revit.
- If a call times out or the reply is lost, the change may have been committed.
  Look it up with `revit_jobs` before you resubmit.
- Verify the result with a read call after the edit.

## API lookup and scripts

- Before you write C# that calls an unfamiliar or mutating Revit API member, look it up with `revit_api_lookup`
  and read any `gotchas` and `transactionRequirements` on the returned members.
  Use `kind: "type"` to see how to create or retrieve a type, and `kind: "member"` for remarks, exceptions and examples.
- Run `revit_execute_code` with `dry_run: true` first. The preview rolls back and reports `blastRadius`:
  added, modified and deleted element counts with the most touched categories.
- Address every `scriptWarnings` entry and any unexpected `blastRadius` count before you run the commit.
- Page long lookup results with `offset` and `nextOffset`; a miss returns a few `nearMatches` to retry with.

## Packs and saved tools

- List what is available with `revit_list_tools`. Read the source with `revit_get_tool` before running a saved tool.
- Install a pack with `revit_install_pack`. The call returns a review; the user checks it in the pack review window
  (`PackReviewWindow`) and must say yes before you pass the `confirm_token`.
- Never install or run a pack the user has not seen reviewed.
