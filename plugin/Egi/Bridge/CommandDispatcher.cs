using System;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace Egi.Bridge;

/// <summary>
/// The agent → plugin half of the bridge. Drains the server's inbound command
/// queue on the framework thread and turns each command into game effects plus
/// a command_ack. Every command passes the <see cref="CommandSafety"/> gate
/// first.
///
/// Threading: Drain() MUST run only on the framework thread (it's called from
/// the PerceptionPump's IFramework.Update tick) because executors read and
/// mutate game state. The inbound queue is filled from the recv-loop threadpool
/// task, which deliberately does no game work — this class is where the
/// push-shaped socket meets the frame-shaped game.
///
/// Ack model (protocol/events.md): synchronous commands get one terminal ack
/// (completed / rejected); commands the body acts out over time get accepted
/// now and completed/failed later. request_mode — the first command on the
/// harness — is synchronous. move_to / stop (the async ones) are next.
/// </summary>
internal sealed class CommandDispatcher
{
    private readonly EgiServer server;
    private readonly ModeHolder mode;
    private readonly DriverHolder driver;
    private readonly MovementController movement;
    private readonly DialogueController dialogue;
    private readonly Func<string, (bool ok, object? data, string? detail)> queryProvider;
    private readonly IPluginLog log;

    public CommandDispatcher(
        EgiServer server,
        ModeHolder mode,
        DriverHolder driver,
        MovementController movement,
        DialogueController dialogue,
        Func<string, (bool ok, object? data, string? detail)> queryProvider,
        IPluginLog log)
    {
        this.server = server;
        this.mode = mode;
        this.driver = driver;
        this.movement = movement;
        this.dialogue = dialogue;
        this.queryProvider = queryProvider;
        this.log = log;
    }

    /// <summary>
    /// Per-frame tick: advance any in-flight async command (movement), then
    /// dispatch everything newly queued. Framework thread only.
    /// </summary>
    public void Tick()
    {
        movement.Tick();
        while (server.InboundReader.TryRead(out var item))
        {
            var (session, payload) = item;
            var id = (string?)payload["id"] ?? "";
            try
            {
                Dispatch(session, id, payload);
            }
            catch (Exception ex)
            {
                // An executor bug must not take down the framework tick.
                log.Error(ex, "egi: command dispatch threw for id={Id}", id);
                Ack(session, id, "failed", code: "command_failed", detail: ex.Message);
            }
        }
    }

    private void Dispatch(EgiSession session, string id, JObject command)
    {
        var type = (string?)command["type"] ?? "";

        if (!CommandSafety.IsKnown(type))
        {
            Ack(session, id, "rejected", code: "unknown_command",
                detail: $"unrecognized command type \"{type}\"");
            return;
        }

        // The driver gate is orthogonal to the commands.md safety matrix: while a
        // human holds the wheel, egi's write commands are suspended so the two
        // never fight over the body. Meta/de-escalation commands (stop, query,
        // request_mode, call_human) still pass. Perception is never gated here —
        // egi keeps experiencing its body while piloted. See DriverHolder.
        if (!driver.EgiDriving && CommandSafety.IsWrite(type))
        {
            Ack(session, id, "rejected", code: "human_driving",
                detail: "the human has the wheel; egi's actions are suspended until they hand it back");
            log.Information("egi: command {Type} id={Id} suspended (human_driving)", type, id);
            return;
        }

        if (!CommandSafety.IsAllowed(type, mode.Current, command, out var denyReason))
        {
            Ack(session, id, "rejected", code: "blocked_by_safety", detail: denyReason);
            log.Information("egi: command {Type} id={Id} blocked_by_safety ({Reason})", type, id, denyReason);
            return;
        }

        switch (type)
        {
            case "move_to":
                movement.BeginMoveTo(session, id, command);
                break;

            case "stop":
                movement.Stop(session, id);
                break;

            case "interact":
                movement.BeginInteract(session, id, command);
                break;

            case "request_mode":
                ExecuteRequestMode(session, id, command);
                break;

            case "call_human":
                ExecuteCallHuman(session, id, command);
                break;

            case "menu_select":
                ExecuteMenuSelect(session, id, command);
                break;

            case "query":
                ExecuteQuery(session, id, command);
                break;

            // Recognized and allowed, but no executor yet (follow,
            // dismiss_dialog, emote, posture). Honest not_implemented rather
            // than silent acceptance.
            default:
                Ack(session, id, "rejected", code: "not_implemented",
                    detail: $"command \"{type}\" is recognized but not yet handled by this build");
                break;
        }
    }

    /// <summary>
    /// menu_select: pick an option from the currently-open choice menu. The
    /// agent already perceived the options via a <c>dialogue</c> event with
    /// <c>options</c> populated; this commits a choice by index. Synchronous —
    /// fire-and-confirm — because the resulting NPC response surfaces through
    /// perception (the next <c>dialogue</c> page), not through the ack data.
    /// Delegates the addon work to <see cref="DialogueController"/>.
    /// </summary>
    private void ExecuteMenuSelect(EgiSession session, string id, JObject command)
    {
        var indexToken = command["index"];
        if (indexToken == null || indexToken.Type != JTokenType.Integer)
        {
            Ack(session, id, "rejected", code: "invalid_argument",
                detail: "menu_select requires an integer \"index\"");
            return;
        }
        var index = (int)indexToken;

        var (status, code, detail) = dialogue.TryMenuSelect(index);
        Ack(session, id, status, code: code, detail: detail);
        log.Information("egi: menu_select id={Id} index={Index} → {Status}", id, index, status);
    }

    /// <summary>
    /// query: pull-shaped information request. The agent already gets most
    /// of the world via push events, but `query` is the "answer right now"
    /// path for state that doesn't have its own event (e.g. the active quest
    /// list). Dispatches to the provider closure that Plugin wires at
    /// startup — keeps this class agnostic of the perception layer.
    /// </summary>
    private void ExecuteQuery(EgiSession session, string id, JObject command)
    {
        var what = (string?)command["what"] ?? "";
        if (string.IsNullOrEmpty(what))
        {
            Ack(session, id, "rejected", code: "invalid_argument",
                detail: "query requires a \"what\" field");
            return;
        }
        var (ok, data, detail) = queryProvider(what);
        if (ok)
        {
            Ack(session, id, "completed", detail: detail ?? what, data: data);
            log.Information("egi: query what={What} → completed", what);
        }
        else
        {
            Ack(session, id, "rejected", code: "not_implemented",
                detail: detail ?? $"query \"{what}\" is not implemented");
        }
    }

    /// <summary>
    /// request_mode: the agent can <em>narrow</em> its own leash but not widen
    /// it. coop → solo is honored; solo → coop needs a human, since letting the
    /// agent grant itself the more-permissive mode would let it unlock content
    /// it's meant to be gated from (see commands.md). Synchronous — one ack.
    /// </summary>
    private void ExecuteRequestMode(EgiSession session, string id, JObject command)
    {
        var requested = (string?)command["mode"] ?? "";
        if (requested != "solo" && requested != "coop")
        {
            Ack(session, id, "rejected", code: "invalid_argument",
                detail: $"mode must be \"solo\" or \"coop\", got \"{requested}\"");
            return;
        }

        var current = mode.Current;
        if (requested == current)
        {
            Ack(session, id, "completed", detail: $"already in {current} mode");
            return;
        }

        if (current == "solo" && requested == "coop")
        {
            Ack(session, id, "rejected", code: "needs_human",
                detail: "switching solo → coop requires human confirmation");
            return;
        }

        // coop → solo: honored.
        mode.Set(requested);
        server.BroadcastEvent(new ModeChangeEvent { Mode = requested });
        Ack(session, id, "completed", detail: $"mode is now {requested}");
        log.Information("egi: mode changed {Old} → {New} (request_mode)", current, requested);
    }

    /// <summary>
    /// call_human: the agent asks for a person — stuck, scared, lonely, in
    /// danger it can't handle, or wanting to hand over the wheel. The plugin's
    /// part is only to emit a help_requested event onto the stream; the consumer
    /// turns that into an out-of-band notification (the human is, by definition,
    /// away in solo). Asking for a human is never unsafe, so there's no mode
    /// gate. Synchronous — acked completed once the event is emitted; whether a
    /// human actually answers is out of band. See commands.md "call_human".
    /// </summary>
    private void ExecuteCallHuman(EgiSession session, string id, JObject command)
    {
        var reason = (string?)command["reason"] ?? "other";
        var message = (string?)command["message"];

        server.BroadcastEvent(new HelpRequestedEvent
        {
            Reason = reason,
            Message = message,
            CommandId = id,
        });
        Ack(session, id, "completed", detail: "a human has been called");
        log.Information("egi: call_human (reason={Reason})", reason);
    }

    private static void Ack(EgiSession session, string id, string status,
        string? code = null, string? detail = null, object? data = null)
    {
        session.TryEnqueue(new CommandAckEvent
        {
            CommandId = id,
            Status = status,
            Code = code,
            Detail = detail,
            Data = data,
        });
    }
}
