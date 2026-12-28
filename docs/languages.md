---
description: "Interface languages of Model MCP for Revit, how the language is chosen, and how to correct a translation."
---

# Interface languages

Model MCP uses the language of Revit for its ribbon tab, windows, dialogs, activity pane and Undo entries.
You do not need to set anything.

![My tools window in twelve languages](assets/v4/languages.png)

| Language | Code | Chosen automatically |
| --- | --- | --- |
| English | `en` | English Revit (US and UK), and every Revit language that is not listed here |
| Ukrainian | `uk` | No, Revit has no Ukrainian version: choose it by hand |
| Russian | `ru` | Russian Revit |
| German | `de` | German Revit |
| Spanish | `es` | Spanish Revit |
| Czech | `cs` | Czech Revit |
| French | `fr` | French Revit |
| Italian | `it` | Italian Revit |
| Polish | `pl` | Polish Revit |
| Portuguese (Brazil) | `pt-BR` | Brazilian Portuguese Revit |
| Chinese (Simplified) | `zh-Hans` | Simplified Chinese Revit |
| Japanese | `ja` | Japanese Revit |
| Korean | `ko` | Korean Revit |

## Choose another language

1. Open the **Model MCP** menu on the **Model MCP** tab and choose **Language**. It is the item with the globe icon.
2. Choose a language, or **Same as Revit** to return to the automatic choice.
3. Select **Save** and restart Revit.

The choice applies to every Revit year on this workstation.
It is stored in `%LOCALAPPDATA%\RevitModelMcp\language.json`; delete the file to return to the automatic choice.
The **Connect AI apps** window of the installer runs outside Revit, so it uses the same file or the language of Windows.

## What stays in English

- Answers to AI apps, logs and the activity log file. The AI app translates its own answer to you.
- The error text of a failed request in the activity pane. It is the same text that the AI app receives.
- Tool ids such as `revit_ping`, command names such as `set-parameter`, setting names and policy keys.
- Names and descriptions of your own tools and of installed packs. They appear as their author wrote them.
- The MSI installer pages and this documentation.
- The small pictures in ribbon tooltips. They contain English words, so they appear only in the English interface.

## Correct a translation

The translations use the terms of Revit in each language, but not every text has been checked by a person who works in Revit in that language.
Corrections are welcome, and you do not need to build the project.

1. Open the file of your language in [`src/RevitModelMcp.Core/Localization/Languages`](https://github.com/sharafutdinovdi/revit-model-mcp/tree/main/src/RevitModelMcp.Core/Localization/Languages).
2. Find the English text. It is the left part of each line; change only the right part.
3. Open a pull request. If you prefer, write the text and your correction in the issue of your language instead.

Rules that the automatic check enforces:

- Keep every placeholder such as `{0}`. It becomes a number or a name, and you can move it within the sentence.
- Texts under `plurals` have one line for each plural form of the language, from the form for 1 to the form for many.
- Do not change the English text on the left. If the English text is wrong, say so in the pull request.

Prefer the word that Revit itself uses in your language, for example for sheet, schedule, workset or view template.
Keep button texts short, because space on the ribbon is limited.
Use the polite form where the language has one.

[`source.json`](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/src/RevitModelMcp.Core/Localization/Languages/source.json) lists the source files that show each text, which helps when the meaning is not clear.

## Add or change a text in the code

Write the English text in the code through `Loc`, then run from the repository root:

```sh
python3 build/ui_strings.py --write
python3 build/ui_strings.py --missing uk
python3 build/ui_strings.py --check
```

`--write` updates `source.json`, `--missing` prints the texts that a language does not have yet, and `--check` is what CI runs.
A pull request with a new text needs that text in every language.
If you do not speak them, ask in the pull request and the maintainer will add the rest.
