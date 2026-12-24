# Modification notice

This repository is a modified version of Glamourer (https://github.com/Ottermandias/Glamourer) by Ottermandias, distributed under the Apache License 2.0 (LICENSE).

It was modified by VierAI between 2026-12-01 and 2026-12-24. The changes are AI generated code and are not supported by the original author. This notice is provided for section 4(b) of the Apache License 2.0.

Files changed relative to upstream commit 82cb3b9 (official Glamourer 1.7.1.3); the submodules (Glamourer.Api, Luna, Penumbra.Api, Penumbra.GameData, Penumbra.String) are unmodified. Each changed or added source file also carries a one-line "Modified by VierAI (2026)" or "Added by VierAI (2026)" header; JSON files cannot hold comments and are covered by this list only:

- .gitmodules (changed; the Luna submodule URL uses HTTPS like the other submodules, so the repository clones without an SSH key)
- .github/workflows/release.yml (removed; upstream's automated release would publish unaudited builds and rewrite repo.json)
- .github/workflows/test_release.yml (removed; same reason)
- Directory.Build.props (added; deterministic builds, /_/ source paths in PDBs)
- Glamourer/Api/ItemsApi.cs (changed; IPC meta state changes use an IPC source)
- Glamourer/Automation/AutoDesignApplier.cs (changed; sticky outfit diagnostics context)
- Glamourer/Config/Configuration.cs (changed; EnableStickyOutfit and StickyDiagnostics settings)
- Glamourer/Designs/IDesignEditor.cs (changed; ApplySettings.SkipActorApply)
- Glamourer/Events/EquippedGearset.cs (changed; sticky outfit subscriber priority)
- Glamourer/Events/StateChanged.cs (changed; sticky outfit subscriber priority)
- Glamourer/Events/StateFinalized.cs (changed; sticky outfit subscriber priority)
- Glamourer/Glamourer.cs (changed; support information names the fork and the sticky outfit settings)
- Glamourer/Glamourer.csproj (changed; fork version and repository URL)
- Glamourer/Glamourer.json (changed; fork name, author, description, version and links)
- Glamourer/Gui/MainWindow.cs (changed; support buttons, including the one in the Penumbra problem window, point to this fork's issues)
- Glamourer/Gui/Materials/AdvancedDyePopup.cs (changed; advanced dye resets are marked as user edits for the sticky outfit)
- Glamourer/Gui/Tabs/SettingsTab/SettingsTab.cs (changed; Keep Sticky Outfit and diagnostics checkboxes)
- Glamourer/Services/FilenameService.cs (changed; sticky outfit file)
- Glamourer/State/InternalStateEditor.cs (changed; diagnostics hooks)
- Glamourer/State/StateApplier.cs (changed; non-redraw customize and stain writes for one actor)
- Glamourer/State/StateEditor.cs (changed; SkipActorApply, per-thread batch source for the sticky outfit)
- Glamourer/State/StateListener.cs (changed; sticky outfit integration in the game update hooks)
- Glamourer/State/StateManager.cs (changed; non-redraw writes, batch source, user advanced dye reset, diagnostics)
- Glamourer/State/StickyDiag.cs (added; optional sticky outfit diagnostics)
- Glamourer/State/StickyOutfitService.cs (added; the sticky outfit; a design apply or revert by the user replaces the stored outfit completely and is captured even inside the load window, advanced dyes removed by the game shortly afterwards are dropped from it, and the sticky file is saved 1 second after a change)
- MODIFICATIONS.md (added; this notice)
- README.md (changed; fork description and install link)
- repo.json (changed; fork plugin repository entry)
- vierai/icon.png (added; fork icon)
