using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;

namespace AetherMarket.UI;

/// <summary>The game's own icon for an item, drawn in front of its name.</summary>
public static class ItemIcon
{
    private static readonly Dictionary<uint, uint> icons = new();

    /// <summary>Set once at start-up; icons are skipped when it's off.</summary>
    public static Configuration? Cfg { get; set; }

    private static uint IconOf(uint itemId)
    {
        if (icons.TryGetValue(itemId, out var i)) return i;
        i = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.Icon ?? 0;
        icons[itemId] = i;
        return i;
    }

    /// <summary>
    /// Draws the icon (one text line tall unless <paramref name="size"/> says otherwise) and leaves the cursor on the
    /// same line after it. Draws nothing for an unknown item, or with icons switched off.
    /// </summary>
    public static void Draw(uint itemId, bool hq = false, float size = 0)
    {
        if (Cfg?.ShowItemIcons == false || itemId == 0) return;
        var icon = IconOf(itemId);
        if (icon == 0) return;
        if (size <= 0) size = ImGui.GetTextLineHeight() + 4;
        var wrap = Services.Textures.GetFromGameIcon(new GameIconLookup(icon, hq)).GetWrapOrEmpty();
        var y = ImGui.GetCursorPosY();
        ImGui.SetCursorPosY(y - 2);
        ImGui.Image(wrap.Handle, new Vector2(size, size));
        if (ImGui.IsItemHovered() && hq) Widgets.Tooltip("High quality");
        ImGui.SameLine(0, 6);
        ImGui.SetCursorPosY(y);
    }
}
