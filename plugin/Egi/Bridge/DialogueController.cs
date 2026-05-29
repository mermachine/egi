using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Egi.Bridge;

/// <summary>
/// Executes the dialogue-UI commands (today: <c>menu_select</c>) on the
/// framework thread. Parallel to <see cref="MovementController"/> — the
/// dispatcher delegates here so the addon-touching code is one focused class
/// and not strewn through <see cref="CommandDispatcher"/>.
///
/// <see cref="PerceptionPump"/> is the read side (it spots a choice/confirm
/// rising edge and emits the <c>dialogue</c> event with options); this class
/// is the write side (the agent answers with <c>menu_select</c>).
///
/// Threading: every method here must be called on the framework thread —
/// FireCallback and ReceiveEvent dispatch into the game's addon callbacks,
/// which require it.
/// </summary>
internal sealed class DialogueController
{
    private readonly IGameGui gameGui;
    private readonly IPluginLog log;

    public DialogueController(IGameGui gameGui, IPluginLog log)
    {
        this.gameGui = gameGui;
        this.log = log;
    }

    /// <summary>
    /// Pick option <paramref name="index"/> on the currently-visible choice
    /// menu. Probes the addons in priority order (SelectString → SelectYesno →
    /// JournalAccept → JournalResult); they're mutually exclusive in practice
    /// so the first visible one wins. Returns the (status, code, detail) tuple
    /// the dispatcher acks with: <c>completed</c> on success,
    /// <c>rejected/no_menu_open</c> if nothing is open, or
    /// <c>rejected/invalid_argument</c> if the index doesn't match. The agent
    /// perceives the *result* via the next dialogue/cutscene event from
    /// <see cref="PerceptionPump"/>; this ack is just "I clicked it."
    /// </summary>
    public unsafe (string status, string? code, string detail) TryMenuSelect(int index)
    {
        if (index < 0)
            return ("rejected", "invalid_argument", $"index {index} must be non-negative");

        if (TryGetVisibleAddon("SelectString", out var ss))
            return PickSelectString((AddonSelectString*)ss, index);
        if (TryGetVisibleAddon("SelectYesno", out var yn))
            return PickSelectYesno((AddonSelectYesno*)yn, index);
        if (TryGetVisibleAddon("JournalAccept", out var ja))
            return PickJournalAccept((AtkUnitBase*)ja, index);
        if (TryGetVisibleAddon("JournalResult", out var jr))
            return PickJournalResult((AtkUnitBase*)jr, index);

        return ("rejected", "no_menu_open", "no choice menu is open");
    }

    private unsafe bool TryGetVisibleAddon(string name, out nint address)
    {
        var p = gameGui.GetAddonByName(name, 1);
        address = p.Address;
        if (address == nint.Zero) return false;
        return ((AtkUnitBase*)address)->IsVisible;
    }

    /// <summary>
    /// SelectString — the standard list-of-options menu. FireCallback with a
    /// single Int AtkValue = index, close=true. Pattern verified against
    /// ECommons' AddonMaster.SelectString.Entry.Select() →
    /// Callback.Fire((AtkUnitBase*)addon, true, index).
    /// </summary>
    private unsafe (string, string?, string) PickSelectString(AddonSelectString* addon, int index)
    {
        var count = (int)addon->PopupMenu.PopupMenu.EntryCount;
        if (index >= count)
            return ("rejected", "invalid_argument",
                $"index {index} out of range (SelectString has {count} option{S(count)})");
        var value = new AtkValue { Type = AtkValueType.Int, Int = index };
        addon->AtkUnitBase.FireCallback(1, &value, close: true);
        log.Information("egi: menu_select → SelectString index={Index}/{Count}", index, count);
        return ("completed", null, $"selected SelectString option {index}");
    }

    /// <summary>
    /// SelectYesno — two-or-three-button confirmation. Index 0 is the primary
    /// (Yes), index 1 is the secondary (No), index 2 is the optional third
    /// button (e.g. "Wait"). Clicks the button directly via the
    /// stored-AtkEvent replay (the ECommons ClickAddonButton recipe), which is
    /// what the Yesno addon expects — FireCallback doesn't reliably trigger
    /// its handler.
    /// </summary>
    private unsafe (string, string?, string) PickSelectYesno(AddonSelectYesno* addon, int index)
    {
        AtkComponentButton* button = index switch
        {
            0 => addon->YesButton,
            1 => addon->NoButton,
            2 => addon->GetComponentButtonById(14), // "Wait"-style third button
            _ => null,
        };
        if (button == null)
            return ("rejected", "invalid_argument",
                $"SelectYesno has no button at index {index}");
        if (!ClickComponentButton((AtkUnitBase*)addon, button))
            return ("failed", "click_failed",
                $"SelectYesno button {index} is disabled or has no stored event");
        log.Information("egi: menu_select → SelectYesno index={Index}", index);
        return ("completed", null, $"selected SelectYesno option {index}");
    }

    /// <summary>
    /// JournalAccept — the quest-offer window. Index 0 = Accept (btn 44),
    /// index 1 = Decline (btn 45). Producer-side text reading lands in Task 13;
    /// the executor exists now so the menu_select wiring is uniform.
    /// </summary>
    private unsafe (string, string?, string) PickJournalAccept(AtkUnitBase* addon, int index)
    {
        var buttonId = index switch { 0 => 44u, 1 => 45u, _ => 0u };
        if (buttonId == 0)
            return ("rejected", "invalid_argument",
                $"JournalAccept has no button at index {index}");
        var button = addon->GetComponentButtonById(buttonId);
        if (button == null)
            return ("failed", "button_missing",
                $"JournalAccept button id={buttonId} not present");
        if (!ClickComponentButton(addon, button))
            return ("failed", "click_failed",
                $"JournalAccept button {index} is disabled or has no stored event");
        log.Information("egi: menu_select → JournalAccept index={Index} (btn={Btn})", index, buttonId);
        return ("completed", null, $"selected JournalAccept option {index}");
    }

    /// <summary>
    /// JournalResult — the quest-completion window. Index 0 = Complete
    /// (CompleteButton), index 1 = Decline (DeclineButton). Reward picking
    /// (when a quest forces a reward choice) is producer-side context for
    /// Task 13+; the executor here only acts on the bottom buttons today.
    /// </summary>
    private unsafe (string, string?, string) PickJournalResult(AtkUnitBase* addon, int index)
    {
        // CompleteButton (id ~37) / DeclineButton — read by id rather than the
        // typed AddonJournalResult fields, so this stays robust against FCS
        // field-renames and parallel to the JournalAccept code path.
        var buttonId = index switch { 0 => 37u, 1 => 38u, _ => 0u };
        if (buttonId == 0)
            return ("rejected", "invalid_argument",
                $"JournalResult has no button at index {index}");
        var button = addon->GetComponentButtonById(buttonId);
        if (button == null)
            return ("failed", "button_missing",
                $"JournalResult button id={buttonId} not present");
        if (!ClickComponentButton(addon, button))
            return ("failed", "click_failed",
                $"JournalResult button {index} is disabled or has no stored event");
        log.Information("egi: menu_select → JournalResult index={Index} (btn={Btn})", index, buttonId);
        return ("completed", null, $"selected JournalResult option {index}");
    }

    /// <summary>
    /// Replay a component button's stored AtkClick event against the addon's
    /// ReceiveEvent — the ECommons ClickAddonButton(this AtkComponentButton,
    /// AtkUnitBase*) recipe. Each button stashes the AtkEvent that was
    /// installed by the addon's setup; we read that, route through the
    /// addon's event listener, and the addon's own click handler runs as if
    /// the user had clicked. Returns false on a disabled button or a missing
    /// stored event (defensive — the button is on screen but unclickable).
    /// </summary>
    private static unsafe bool ClickComponentButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (addon == null || button == null) return false;
        if (!button->IsEnabled) return false;
        var ownerNode = button->AtkComponentBase.OwnerNode;
        if (ownerNode == null) return false;
        if (!ownerNode->AtkResNode.IsVisible()) return false;

        var evt = (AtkEvent*)ownerNode->AtkResNode.AtkEventManager.Event;
        if (evt == null) return false;

        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
        return true;
    }

    private static string S(int n) => n == 1 ? "" : "s";
}
