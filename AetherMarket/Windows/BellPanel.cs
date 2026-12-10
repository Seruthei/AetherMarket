using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AetherMarket.Windows;

/// <summary>
/// Small panel pinned to the right of the summoning bell's retainer list: which retainers
/// have undercut items, what each has listed, and one-click re-checks.
/// </summary>
public sealed class BellPanel : Window
{
    private const float Pad = 14;
    private readonly Configuration cfg;
    private readonly Runner runner;
    private readonly Undercuts undercuts;
    private readonly MainWindow main;

    public BellPanel(Configuration cfg, Runner runner, Undercuts undercuts, MainWindow main)
        : base("AetherMarket bell###AetherMarketBell",
               ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize |
               ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav |
               ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse)
    {
        this.cfg = cfg;
        this.runner = runner;
        this.undercuts = undercuts;
        this.main = main;
        RespectCloseHotkey = false;
        IsOpen = true;
    }

    // The note being edited (one at a time).
    private ulong noteFor;
    private string noteName = "", noteBuf = "";
    private bool focusNote;

    private void DrawNoteEditor()
    {
        if (!ImGui.BeginPopup("##noteedit")) { noteFor = 0; return; }
        if (ImGui.IsWindowAppearing()) focusNote = true;
        Widgets.Colored($"Note for {noteName}", Theme.TextMuted);
        if (focusNote) { ImGui.SetKeyboardFocusHere(); focusNote = false; }
        ImGui.SetNextItemWidth(Theme.Px(240));
        bool enter = ImGui.InputTextWithHint("##notetxt", "e.g. Ingots/Ore/Stone", ref noteBuf, 60, ImGuiInputTextFlags.EnterReturnsTrue);
        if (enter || Widgets.Button("Save##notesave", ButtonKind.Primary)) { SaveNote(noteBuf); ImGui.CloseCurrentPopup(); }
        ImGui.SameLine();
        if (Widgets.Button("Clear##noteclr", ButtonKind.Secondary)) { SaveNote(""); ImGui.CloseCurrentPopup(); }
        ImGui.EndPopup();
    }

    private void SaveNote(string text)
    {
        text = text.Trim();
        if (text.Length == 0) cfg.RetainerNotes.Remove(noteFor);
        else cfg.RetainerNotes[noteFor] = text;
        cfg.Save();
    }

    public override bool DrawConditions() => cfg.ShowBellPanel && GameUi.AddonRect("RetainerList") != null;
    public override void PreDraw()
    {
        if (GameUi.AddonRect("RetainerList") is var (pos, size))
        {
            Position = pos + new Vector2(size.X + 6, 0);
            PositionCondition = Dalamud.Bindings.ImGui.ImGuiCond.Always;
        }
        Theme.Push();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Pad, 12));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8, 6));
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar(2);
        Theme.Pop();
    }

    public override void Draw()
    {
        var all = undercuts.All;
        Widgets.Heading("AetherMarket", 1.1f, Theme.Text);
        ImGui.SameLine();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
        if (all.Count > 0) Widgets.Pill($"{all.Count} UNDERCUT", Theme.Red);
        else Widgets.Pill("ALL CHEAPEST", Theme.Teal);

        const float nameW = 120, cntW = 110, valW = 70, noteW = 150;
        Widgets.Colored("RETAINER", Theme.TextFaint);
        ImGui.SameLine(Pad + nameW); Widgets.Colored("UNDERCUTS", Theme.TextFaint);
        ImGui.SameLine(Pad + nameW + cntW); Widgets.Colored("LISTED", Theme.TextFaint);
        ImGui.SameLine(Pad + nameW + cntW + valW); Widgets.Colored("NOTE", Theme.TextFaint);
        Widgets.Tip("Your own label per retainer (e.g. Ingots/Ore/Stone). Click a note to change it. " +
                    "It's also shown beside the name on the game's retainer list.");

        foreach (var r in GameUi.GetRetainers())
        {
            int n = undercuts.CountFor(r.Id);
            var p = ImGui.GetCursorScreenPos();
            float lh = ImGui.GetTextLineHeight();
            var rowSize = new Vector2(nameW + cntW + valW, lh + 6);

            ImGui.PushID((int)(r.Id & 0x7FFFFFFF));
            bool clicked = ImGui.InvisibleButton("##ret", rowSize);
            bool hov = ImGui.IsItemHovered();
            if (hov) { ImGui.SetMouseCursor(ImGuiMouseCursor.Hand); Widgets.Tooltip(n > 0 ? $"See {r.Name}'s undercut items" : $"Open {r.Name} in AetherMarket"); }
            var dl = ImGui.GetWindowDrawList();
            if (hov) dl.AddRectFilled(p - new Vector2(6, 0), p + rowSize + new Vector2(6, 0), Theme.U32(Theme.CardHover), 6);

            dl.AddText(p + new Vector2(0, 3), Theme.U32(Theme.Text), r.Name);
            var cnt = n > 0 ? $"{n} undercut" : "—";
            dl.AddText(p + new Vector2(nameW, 3), Theme.U32(n > 0 ? Theme.Red : Theme.TextFaint), cnt);
            dl.AddText(p + new Vector2(nameW + cntW, 3), Theme.U32(Theme.TextMuted), Undercuts.Gil(undercuts.ListedValue(r.Id)));

            // Note: click to edit.
            ImGui.SameLine(0, 0);
            var np = ImGui.GetCursorScreenPos();
            bool editNote = ImGui.InvisibleButton("##note", new Vector2(noteW, lh + 6));
            bool nhov = ImGui.IsItemHovered();
            var note = cfg.RetainerNotes.TryGetValue(r.Id, out var nt) ? nt : "";
            if (nhov) { ImGui.SetMouseCursor(ImGuiMouseCursor.TextInput); Widgets.Tooltip(note.Length > 0 ? "Click to change this note" : "Click to add a note"); }
            var shown = note.Length > 0 ? Widgets.Fit(note, noteW - 6) : nhov ? "+ add note" : "";
            if (shown.Length > 0) dl.AddText(np + new Vector2(0, 3), Theme.U32(note.Length > 0 ? Theme.Teal : Theme.TextFaint), shown);
            if (editNote) { noteFor = r.Id; noteName = r.Name; noteBuf = note; ImGui.OpenPopup("##noteedit"); }
            if (noteFor == r.Id) DrawNoteEditor();
            ImGui.PopID();

            if (clicked) main.OpenUndercuts(n > 0 ? r.Id : null);
        }

        ImGui.Dummy(new Vector2(0, 2));
        Widgets.Colored($"{Undercuts.Gil(undercuts.ListedValue())} gil listed in total", Theme.TextMuted);

        if (all.Count > 0)
        {
            if (Widgets.Button($"Re-check {all.Count} undercut##bellrc", ButtonKind.Primary, enabled: !runner.Running))
                runner.Start(targets: undercuts.Targets());
            Widgets.Tip("Price-check and undercut only the undercut items, nothing else.");
            ImGui.SameLine();
        }
        if (Widgets.Button("Open##bellopen", ButtonKind.Secondary)) main.IsOpen = true;
    }
}
