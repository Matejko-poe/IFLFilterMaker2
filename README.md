# IFLFilterMaker2

PoE 2 port of [IFLFilterMaker](https://github.com/Matejko-poe/IFLFilterMaker): an ExileCore2 plugin that builds **IFL item filter rules** from real items. See [GUIDE.md](GUIDE.md) for usage.

## Install
1. Copy this folder to `<HUD>\Plugins\Source\IFLFilterMaker2\` (the PoE 2 HUD that contains `ExileCore2.dll`). The HUD compiles it on start.
2. To build by hand, set the environment variable `exilecore2Package` to the HUD folder and run `dotnet build`. Requires .NET 10.
3. The plugin uses `ItemFilterLibrary.dll` shipped with the PoE 2 HUD.

## Port status
- Builds with 0 errors and 0 warnings against ExileCore2 (.NET 10).
- **Not yet verified in game**: item scanning, `Mods.dat` tiers, inventory/stash highlighting and the rule editor still need a test in the PoE 2 client.
- Removed PoE 1-only conditions that the PoE 2 `ItemFilterLibrary` does not have: largest link, fractured/scourge/crucible mods, map "more maps/scarabs/currency", occupied and blighted/uber.
- Some PoE 1 conditions (influences, veiled, synthesised, delirium) are still in the extras list; they only appear when an item has a non-zero value, which should not happen in PoE 2.
- Hotkeys switched to `HotkeyNodeV2` (defaults F8 capture, F9 library). Rules and the library are stored per plugin config folder, so PoE 1 libraries are not shared.
