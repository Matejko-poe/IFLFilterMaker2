# IFLFilterMaker2

PoE 2 port of [IFLFilterMaker](https://github.com/Matejko-poe/IFLFilterMaker): an ExileCore2 plugin that builds **IFL item filter rules** from real items. See [GUIDE.md](GUIDE.md) for usage.

## Install
1. Copy this folder to `<HUD>\Plugins\Source\IFLFilterMaker2\` (the PoE 2 HUD that contains `ExileCore2.dll`). The HUD compiles it on start.
2. To build by hand, set the environment variable `exilecore2Package` to the HUD folder and run `dotnet build`. Requires .NET 10.
3. The plugin uses `ItemFilterLibrary.dll` shipped with the PoE 2 HUD.

## Port status
- Builds with 0 errors and 0 warnings against ExileCore2 (.NET 10).
- **Verified in game (2026-12-07):** the plugin loads in the PoE 2 HUD, its settings window opens, `Mods.dat` is read live and the **Verify Mods.dat vs poe2db** button runs (see below). The PoE 2 client used was the pre-1.0.0 build.
- **Still not verified in game**: item scanning, inventory/stash highlighting, hotkeys and the rule editor on real items.
- Removed PoE 1-only conditions that the PoE 2 `ItemFilterLibrary` does not have: largest link, fractured/scourge/crucible mods, map "more maps/scarabs/currency", occupied and blighted/uber.
- Some PoE 1 conditions (influences, veiled, synthesised, delirium) are still in the extras list; they only appear when an item has a non-zero value, which should not happen in PoE 2.
- Hotkeys switched to `HotkeyNodeV2` (defaults F8 capture, F9 library). Rules and the library are stored per plugin config folder, so PoE 1 libraries are not shared.

## poe2db data
- `Data/poe2db_mods.json` holds the regular mod tier ladders (tier level, roll ranges) of all 74 item classes, downloaded from [poe2db.tw](https://poe2db.tw/). The site embeds this data in each item-class page, so no API is needed.
- Refresh it after a patch with `python tools/fetch_poe2db.py` (standard library only), then rebuild.
- The plugin still reads tiers live from the game's `Mods.dat`. The poe2db copy is used as a **fallback** when the game data gives no ladder (0 or 1 tier), and for the **Verify Mods.dat vs poe2db** button in the plugin settings, which lists every tier whose level or ranges differ.
- The poe2db values are display data from the site and can lag behind (or run ahead of) the installed game version.

### Verification result (2026-12-07, pre-1.0.0 client, poe2db copy from the same day)
- **1498** `Mods.dat` tiers match poe2db, **1059** differ, **2571** are not on poe2db (other domains, e.g. non-item mods).
- The differences are expected: poe2db already shows newer values than the installed client (for example the three life and mana percent tiers differ). The plugin is not affected, because it reads `Mods.dat` live and uses poe2db only as a fallback.
- Many differing entries are hybrid mods with several ranges (e.g. armour + evasion). Whether those are real version differences or a comparison issue is **not yet confirmed**.
- Next step: after the 1.0.0 release, run `python tools/fetch_poe2db.py`, rebuild and repeat the check. The match count should rise.
