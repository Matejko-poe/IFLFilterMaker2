# IFLFilterMaker2

PoE 2 port of [IFLFilterMaker](https://github.com/Matejko-poe/IFLFilterMaker): an ExileCore2 plugin that builds **IFL item filter rules** from real items. See [GUIDE.md](GUIDE.md) for usage.

## Install
Copy this folder to `<HUD>\Plugins\Source\IFLFilterMaker2\`; the PoE 2 HUD compiles it on start (needs .NET 10).

## poe2db data
- `Data/poe2db_mods.json` holds the regular mod tier ladders (tier level, roll ranges) of all 74 item classes, downloaded from [poe2db.tw](https://poe2db.tw/). The site embeds this data in each item-class page, so no API is needed.
- Refresh it after a patch with `python tools/fetch_poe2db.py` (standard library only), then rebuild.
- The plugin still reads tiers live from the game's `Mods.dat`. The poe2db copy is used as a **fallback** when the game data gives no ladder (0 or 1 tier), and for the **Verify Mods.dat vs poe2db** button in the plugin settings, which lists every tier whose level or ranges differ.
- The poe2db values are display data from the site and can lag behind (or run ahead of) the installed game version.

### Verification result (2026-12-07, pre-1.0.0 client, poe2db copy from the same day)
- **1498** `Mods.dat` tiers match poe2db, **1059** differ, **2571** are not on poe2db (other domains, e.g. non-item mods).
- The differences are expected: poe2db already shows newer values than the installed client (for example the three life and mana percent tiers differ). The plugin is not affected, because it reads `Mods.dat` live and uses poe2db only as a fallback.
