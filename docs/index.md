---
title: "Model MCP: MCP server for Autodesk Revit 2022-2027"
description: "Model MCP connects AI assistants to live Revit 2022-2027 models for BIM coordination, native authoring, and reviewed changes with Undo and read-only controls."
---

# Model MCP for Revit

Model MCP connects AI assistants to live Autodesk Revit models for queries, BIM coordination, and model edits with one named Undo entry per committed transactional change.
Supports **Revit 2022-2027 on Windows** with optional read-only mode.

![Model MCP 3.0.0: the Design Kit UI for Revit](assets/social-card.png)

## What is new in 3.0.0

- **Design Kit UI.** Every Revit window follows one calm engineering look in Light and Dark themes. See the [Design Kit](design/ui-kit.md).
- **One ribbon tab.** Everything lives on the `Model MCP` tab. Tool packs sit next to the product panel in `Large` or `Compact` layouts.
- **Shareable packs.** Export tools to a `.mcptools.json` pack and install it after review. Try [`model-qa-starter.mcptools.json`](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/examples/model-qa-starter.mcptools.json).
- **Result cards and tables.** Tool results show as clean cards and a sortable `DataGrid`.
- **Pack builder skill.** [`revit-tool-pack-builder`](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/skills/revit-tool-pack-builder/SKILL.md) guides you from an idea to a tested pack.

![Model MCP ribbon tab in Revit 2026 with tool packs next to the Model MCP panel](assets/v3/ribbon-packs.png)
![My tools window with Large and Compact pack layouts](assets/v3/my-tools-layout.png)
![Install pack review window](assets/v3/install-pack.png)
![Result card](assets/v3/result-cards.png)
![Result table](assets/v3/result-table.png)

Read more in [My tools](my-tools.md) and the [installation guide](install.md).

## Used in production

Teams use Model MCP for daily QA, coordination and handover checks.
See [adopters and case studies](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/ADOPTERS.md), or add your own.

## Install with an AI agent

Paste this prompt into a local installation agent:

```text
Install Model MCP for Revit from https://github.com/sharafutdinovdi/revit-model-mcp. Follow docs/agent-install.md exactly.
```

[Agent installation guide](agent-install.md) covers the published MSI, checksum verification, client registration, and diagnostics.

## Guides

- [Connect Claude to Revit](guides/connect-claude-to-revit.md)
- [Connect ChatGPT, Codex, Cursor or VS Code to Revit](guides/connect-chatgpt-codex-cursor-vscode-to-revit.md)
- [Revit MCP servers compared](guides/revit-mcp-servers-compared.md)
- [AI model coordination in Revit](guides/ai-model-coordination-in-revit.md)
- [Build a BIM model in Revit with AI](guides/build-bim-model-in-revit-with-ai.md)
- [Is it safe? Read-only, Undo and privacy](guides/safety.md)
- [FAQ](guides/faq.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/hero-dark.webp">
  <img alt="Model MCP for Autodesk Revit" src="assets/hero-light.webp" width="1200">
</picture>

[Tools](tools.md) · [Prompts](prompts.md) · [Requirements and installation](install.md) · [Latest release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest) · [Tested clients](tested-clients.md)
