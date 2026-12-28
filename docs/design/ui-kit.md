---
description: "Model MCP Design Kit for Revit dialogs, saved tools, icons, typography, themes and layout rules."
---

# Model MCP Design Kit

## Purpose

The Design Kit keeps Revit UI predictable and ergonomic.
It covers saved tools, tool packs and native add-in dialogs.
The [Design Kit guide](../../server/revit_model_mcp/guides/ui-kit.md) is the source of truth for form blocks, wording, typography, icons, and palettes.
The MCP server publishes that file as `revit://guides/ui-kit`.
See [My tools](../my-tools.md) for saved-tool limits and the run flow.

## Implementation map

Paths are relative to `src/RevitModelMcp.Addin/`.

| File | Responsibility |
| --- | --- |
| `Ui/Kit/KitTheme.cs` | Applies palette, fonts, text rendering and window chrome; follows theme changes |
| `Ui/Kit/KitTokensLight.xaml` | Light palette |
| `Ui/Kit/KitTokensDark.xaml` | Dark palette |
| `Ui/Kit/KitStyles.xaml` | Control styles, `MonoFont`, `PrimaryButton`, badges and alerts |
| `Ui/Kit/BimIconKit.cs` | Vector icons, accents, logo and bitmap rendering |
| `Ui/Kit/CodeDiffViewer.cs` | C# source and unified diff viewer |
| `Ui/Kit/KitDialog.cs` | Confirmation and notice dialogs |
| `Resources/Fonts/` | `Inter` and `Archivo` font files with `OFL-NOTICE.txt` (SIL Open Font License 1.1) |
| `Control/RibbonToolRunner.cs` | Plain saved-tool parameter form, progress, and result |
| `Catalogue/HouseTheme.cs` | Design Kit attachment and high-contrast overrides for catalogue and pack windows |
| `Catalogue/PackReviewWindow.xaml` | Install, update, details, and removal review with source and code diff tabs |
| `Catalogue/RibbonLayoutWindow.xaml` | Arrange ribbon dialog with preview, ribbon groups and their tools |
| `PackForms/PackRunWindow.xaml` | Generated pack input, preview, progress, and result shell |
| `Consent/ConsentWindow.cs` | Runtime approval and source review |

## Pack authoring

The guide's [pack form blocks](../../server/revit_model_mcp/guides/ui-kit.md#pack-form-blocks) table describes every version 2 block and its rendering.
Pack authors declare fields and return structured receipts; the add-in owns the WPF and approval flow.
