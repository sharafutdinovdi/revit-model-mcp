---
title: "Model MCP: MCP server for Autodesk Revit 2022-2027"
description: "Model MCP connects AI assistants to live Revit 2022-2027 models for BIM coordination, native authoring, and reviewed changes with Undo and read-only controls."
---

# Model MCP for Revit

Model MCP connects AI assistants to live Autodesk Revit models for queries, BIM coordination, and model edits with one named Undo entry per committed transactional change.
Supports **Revit 2022-2027 on Windows** with optional read-only mode.

![Model MCP for Autodesk Revit: ribbon, result window and activity list](assets/social-card.png)

## What is new in 4.0.0

- **My tools.** One list for your own tools and packs, with search, an **On ribbon** switch and a **Run** button for every tool. See the [My tools guide](my-tools.md).
- **Your ribbon.** Choose up to 8 favorites and put the other tools in your own groups. See [Arrange the ribbon](my-tools.md#arrange-the-ribbon).
- **Connect AI app.** One row for each AI app shows if it is connected. Your own settings stay as they are.
- **Safer scripts.** Check code without running it, test saved tools without changing the model, and stop a runaway loop. See [the limits](actions.md#execute-c-code).
- **Revit API reference.** Check which Revit versions from 2022 to 2027 have an API member.

See the [full list](roadmap.md#version-400).
The server and the add-in must have the same major version: update both.

![Model MCP ribbon tab in Revit 2026 with favorites, groups and small buttons](assets/v4/ribbon.png)
![My tools window with a search box and an On ribbon switch for every tool](assets/v4/my-tools.png)
![Arrange ribbon window with favorites and groups](assets/v4/arrange-ribbon.png)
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
