# IFLFilterMaker2

An ExileCore2 plugin (Path of Exile 2) that builds **IFL item filter rules** from real items.
Hover an item, press a key, tick the things you want to copy, and the plugin writes the rule for you.
Rules are saved in a library, so you can reuse them, combine them and add them to any `.ifl` filter file.

## Quick start

1. Put the plugin folder in `Plugins\Source` of your HUD. ExileCore2 compiles it on start. Enable it in the plugin list.
2. Hover an item and press **F8**. The rule editor opens.
3. Tick the conditions you want. Change the numbers if needed.
4. Press **Save to library**, or **Append** to write the rule straight into a filter file.

Hotkeys can be changed in the plugin settings.

| Key | What it does |
|-----|--------------|
| F8  | Scan the hovered item and open the editor |
| F9  | Open or close the rule library |

## The editor

Every line is one condition. Tick it to include it in the rule.

- **NOT** (next to the tick box) turns the condition around: the rule then matches items that do *not* have it.
- **min / max** set the allowed range of a value. Untick one to leave that side open.
  - `=` sets exactly the item's value. `>=` sets "at least the item's value". `tier` sets the full roll range of the current tier.
- **Mods** can be matched by tier:
  - **any tier** (on) matches the mod at every tier. Turn it off to match one exact tier.
  - **T+ / T-** move to a better or worse tier. The roll range and the minimum follow the tier.
  - If you type a new minimum, the shown tier follows the value.
- **Colors:** blue = prefix, amber = suffix, purple = implicit/enchant, teal = summed values, grey = base and item stats.
- **Summed values:** add several mods together, for example total resistances, attributes, or life (including life from Strength, 2 Str = 1 life). The minimum follows the mods above it. Type your own number to stop that.
- **+ More conditions:** extra conditions such as requirements, stack size, influences, map and flask stats.
- **Match at least N:** require only N of the ticked mods instead of all of them. 0 means all.
- **Presets:** set all mods to a chosen tier at once, or lower every minimum by a percentage.
- **Generated rule:** the text of the rule. The line "Matches the source item" tells you if the rule still matches the item you scanned. A red message means the rule does not compile.
- **Add name as // comment:** optional. Off by default, because some filters do not like comments.

## The library

Open it with F9.

- Saved rules can be edited, duplicated, deleted and copied (**Copy rule**).
- When you hover an item, the list shows which saved rules match it.
- Tick several rules to write them together into one file.

### Collecting mods from several items

Scan a first item and save the rule. Scan another item, tick its mods, pick the saved rule in **Add ticked mods to rule** and press **Add mods**. The mods join the rule as one pool. A mod that is already there gets a wider range instead of a copy. The rule then matches items that have at least 1 of the pool mods (change "Match at least" to change this).
Only mods are added. Base, class and other conditions stay as they are in the saved rule.

### Import and export

Press **Import / export +** in the library.

- **Import .ifl file** reads an existing filter file. Every block separated by a blank line becomes a rule marked `[imported]`. The text is kept exactly as written, and **Edit** opens it as plain text with a compile check. Imported rules can be copied, tested on hovered items, highlighted in your inventory, and written to other files like any other rule.
- **Export selected / all** writes the ticked rules (or all rules) to a `.json` file in the plugin's `Exports` folder, so you can share them.
- **Import library (.json)** loads such a file and adds its rules. Rules that are already in your library are skipped.

Choose a file from the list or paste a full path.

## Writing to filter files

Rules go to a folder of `.ifl` files. A `Default.ifl` is created for you and selected by default. Pick another file in the list, or type a new name and press **Create**.
Before a file is changed, a `.bak` copy of it is made.

## Test on your items

Tick **Highlight in inventory / stash**. Open your inventory (and a stash tab). Items that match the rule get a frame, and the plugin shows how many visible items match. Useful to check that a rule is not too wide or too narrow.

## Plugin settings

- Hotkeys, rules folder (empty = the plugin's own folder), highlight color, and the source-item test.
- **Validate library:** checks every saved rule against the current game data (mods that no longer exist, changed roll ranges, rules that do not compile).
- **Refresh tiers in all rules:** reloads tier data from the game. Your min/max values stay.
- Mods and tiers are read from the game files, so there is no database to update after a patch. Run **Validate library** after a patch to find old rules.

## Where files are stored

Inside the plugin's config folder (`config\IFLFilterMaker`):

- `library.json` - your saved rules
- `Filters\` - the `.ifl` files the plugin writes (default: `Default.ifl`)

## Good to know

- Rules use the ItemFilterLibrary syntax (C# expressions on the item). They work in any plugin that loads `.ifl` files with that library, for example PickIt.
- If a patch breaks the game offsets, scanning items stops working until ExileCore2 is updated.
