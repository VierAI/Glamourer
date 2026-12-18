# Glamourer (VierAI-fied)

Unofficial VierAI-fied fork of [Glamourer](https://github.com/Ottermandias/Glamourer) by Ottermandias.
**AI generated code: unofficial build, not supported by the original author.** Please don't report issues from this build upstream or ask for help with it on the official Discord; use [this repository's issues](https://github.com/VierAI/Glamourer/issues) instead.

Requires https://github.com/xivdev/Penumbra to be installed and active.

## Installing

Uninstall the official Glamourer first; your designs and settings stay in the same config folder. Then copy

`https://raw.githubusercontent.com/VierAI/DalamudPlugins/main/vierai.json`

to your custom plugin repositories in Dalamud (Settings > Experimental) and install "Glamourer (VierAI-fied)".

## What is different

- **Keep Sticky Outfit** (Glamourer Behavior): the last look you set yourself is saved per character and re-applied after zone changes, teleports, house entry and relogs. Automation only overrides it after a job, class or gear set change; reverting clears it.
- Fixes for bust size and dyes being reset by the game after loading.

See [MODIFICATIONS.md](MODIFICATIONS.md) for the list of changed files. Licensed under the Apache License 2.0, like upstream (see [LICENSE](LICENSE)).
