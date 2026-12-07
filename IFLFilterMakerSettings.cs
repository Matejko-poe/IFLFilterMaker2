using System.Windows.Forms;
using ExileCore2.Shared.Attributes;
using System.Drawing;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace IFLFilterMaker2;

public class IFLFilterMakerSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new ToggleNode(true);

    [Menu("Capture hotkey", "Hover an item and press this key to open the rule editor")]
    public HotkeyNodeV2 CaptureKey { get; set; } = new HotkeyNodeV2(Keys.F8);

    [Menu("Library hotkey", "Toggle the saved rules library window")]
    public HotkeyNodeV2 LibraryKey { get; set; } = new HotkeyNodeV2(Keys.F9);

    [Menu("Rules folder", "Folder with .ifl files (empty = this plugin's own config\\IFLFilterMaker\\Filters)")]
    public TextNode RulesFolder { get; set; } = new TextNode("");

    [Menu("Highlight matches in inventory / stash", "Default state of the highlight checkbox in the editor and library")]
    public ToggleNode HighlightInventory { get; set; } = new ToggleNode(true);

    [Menu("Highlight color", "Frame drawn around inventory / stash items that match the rule")]
    public ColorNode HighlightColor { get; set; } = new ColorNode(Color.LimeGreen);

    [Menu("Test rule against source item")]
    public ToggleNode LiveTest { get; set; } = new ToggleNode(true);
}
