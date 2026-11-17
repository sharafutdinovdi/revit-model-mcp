---
description: "Experimental local-model setup, inspection preset, first-call measurements, and client approval requirements."
---

# Use Model MCP with a local model

**Experimental:** local-model results cover first tool selection, not completed Revit tasks.
A local MCP client and a local model run on the user's machine.
The Model MCP server runs next to the client and connects to Revit locally on Windows or through the unchanged [SSH transport](../transport.md).
Revit still runs on Windows.

## Configure the client

[LM Studio](https://lmstudio.ai/docs/app/mcp) and [Jan](https://docs.jan.ai/desktop/mcp) document stdio MCP support with per-call approval.
Neither client has been tested with Model MCP; see [tested clients](../tested-clients.md).
The Ollama measurement below does not validate either client's inference runtime or MCP integration.

Clients that accept an `mcpServers` configuration use an executable in `command`, its argument list in `args`, and server environment variables in `env`:

```json
{
  "mcpServers": {
    "revit-model-mcp": {
      "command": "uvx",
      "args": ["revit-model-mcp"],
      "env": {
        "REVIT_MCP_TOOLSETS": "preset:local"
      }
    }
  }
}
```

Retain the existing transport environment settings from the [installation guide](../agent-install.md#register-the-server).
On macOS or Linux, configure the SSH transport; the default local transport requires Windows.
The same preset is available from a shell:

```sh
REVIT_MCP_TOOLSETS=preset:local uvx revit-model-mcp
```

Restart the server connection after changing the selection.
`preset:local` alone exposes 20 inspection tools without automatic `core`, Revit model edits or session actions.
Its [explicit allowlist](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/server/revit_model_mcp/toolsets.py) includes sheet and view inspection.
Combining `preset:local` with another preset or toolset uses the union including `core`; `all` exposes every tool.
The preset does not make the file system read-only and does not replace the [workstation read-only lock](../actions.md#read-only-mode).
`revit_model_health` and `revit_model_audit` retain `readOnlyHint=false` for optional report and history writes.

- Keep per-call approval enabled in the client and review the tool and arguments before approval.
- Never allow all tools globally.
- Raise the client tool timeout above the tool's `timeout_seconds` (default 120 seconds) and use the [product's own timeouts](../tools.md#toolsets) for long operations.

No additional system instruction is suggested: the extra instruction tested in the measurement reduced Qwen3 14B's full-intent score from 21/45 to 12/45.

## Measured first-call results

The 2026-11-17 measurement used an Apple M5 Pro with 24 GB memory, Ollama, a 16k context and temperature 0.
Each selection received 15 prompts with three trials per prompt.
The local selection used the same allowlist now exposed by `preset:local`.
No generated call was executed against Revit.

| Model | Fully intended first call with `preset:local` | With `preset:audit` |
| --- | ---: | ---: |
| Qwen3 14B | 21/45 | 15/45 |
| Qwen3 8B | 9/45 | 9/45 |

Mean first-call latency for Qwen3 14B with the local selection was about 1.7 seconds.
A separate 27B trial used a 32k context and a 300-second request timeout; it did not fit the intended interactive workload in 24 GB and timed out without returning a tool call.
These numbers describe the first tool call only, not completed Revit tasks or a general success probability.
The 14B gain came from newly available sheet and unplaced-view retrieval; shared-capability prompts showed no full-intent improvement over audit.

For Qwen3 14B with the local selection, these requests produced the intended first call in 3 of 3 trials:

- List currently open models, not open another model.
- Count walls on a level.
- List sheets and unplaced views.
- Find doors without a fire rating value.
- Find rooms without a number.
- Read parameters of one element.

Warning groups, model health, links, families by instance count, views without a template, worksets, grids and doors per level did not reach that bar.
Actual category localization, element IDs, paging, follow-up reasoning and completed Revit operations remain outside this measurement.
