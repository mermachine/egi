// Egi protocol types. Hand-maintained to mirror protocol/schemas/*.json.
// Canonical prose docs live in protocol/events.md and protocol/commands.md.

export const PROTOCOL_VERSION = 1;

export type Mode = "solo" | "coop";

/**
 * Who currently holds the wheel. **Orthogonal to `Mode`:** mode is the standing
 * supervision posture (is a human watching?), driver is who is issuing actions
 * *right now*. When the driver is "human", egi's write commands are suspended —
 * the human has taken manual control — but perception keeps streaming. See
 * protocol/events.md `driver_change`.
 */
export type Driver = "egi" | "human";

export interface Character {
  name: string;
  world: string;
  dataCenter: string;
  /** Job/class abbreviation, e.g. "ACN", "SMN", "WHM". */
  job: string;
  level: number;
}

export interface Entity {
  id: string;
  kind: "monster" | "npc" | "player" | "object";
  name: string;
  level: number | null;
  hostile: boolean;
  distance: number;
}

export interface DialogueOption {
  index: number;
  text: string;
}

export type ChatChannel =
  | "say"
  | "yell"
  | "shout"
  | "tell"
  | "party"
  | "alliance"
  | "fc"
  | "novice"
  | "system"
  | `linkshell:${1 | 2 | 3 | 4 | 5 | 6 | 7 | 8}`
  | `cwlinkshell:${1 | 2 | 3 | 4 | 5 | 6 | 7 | 8}`;

/** Channels the agent is allowed to *send* on (subset of ChatChannel). */
export type ChatSendChannel = Extract<
  ChatChannel,
  "say" | "tell" | "party" | "fc" | `linkshell:${number}` | `cwlinkshell:${number}`
>;

// ----- Events (plugin → agent) -----

interface BaseEvent {
  type: string;
  /** ISO 8601 UTC. */
  timestamp: string;
}

export interface WelcomeEvent extends BaseEvent {
  type: "welcome";
  protocolVersion: number;
  character: Character;
  mode: Mode;
  /** Who holds the wheel at connect time. See {@link Driver}. */
  driver: Driver;
}

export interface ModeChangeEvent extends BaseEvent {
  type: "mode_change";
  mode: Mode;
}

/**
 * Who holds the wheel changed. When `driver` is "human", egi's *write* commands
 * (move_to, interact, menu_select, …) are suspended and any in-flight movement
 * is cancelled; perception keeps streaming and meta commands (query,
 * request_mode, call_human, stop) are still honored. Flip back to "egi" to
 * resume autonomy. Orthogonal to `mode_change`.
 */
export interface DriverChangeEvent extends BaseEvent {
  type: "driver_change";
  driver: Driver;
}

export interface ZoneChangeEvent extends BaseEvent {
  type: "zone_change";
  from: string | null;
  to: string;
  territoryId: number;
}

export interface LocationEvent extends BaseEvent {
  type: "location";
  x: number;
  y: number;
  z: number;
  /** Heading in radians. */
  heading: number;
  zone: string;
}

export interface EntityNearbyEvent extends BaseEvent {
  type: "entity_nearby";
  entities: Entity[];
}

/** One speaker's contiguous turn within a dialogue scene block or cutscene chunk. */
export interface DialogueLine {
  /** null for unattributed narration / on-screen text. */
  speaker: string | null;
  text: string;
}

export interface DialogueEvent extends BaseEvent {
  type: "dialogue";
  /** Quest/event name when the plugin can resolve it, else null. */
  scene: string | null;
  /** Scene block: contiguous lines of one conversation, same-speaker entries concatenated. */
  lines: DialogueLine[];
  /** Present only when the block paused for a player choice. */
  options?: DialogueOption[];
}

export interface CutsceneEvent extends BaseEvent {
  type: "cutscene";
  /** A token-budgeted chunk of the cutscene; same-speaker lines concatenated. */
  lines: DialogueLine[];
  /** Zero-based index of this chunk within the cutscene. */
  chunk: number;
  /** True when further chunks of this same cutscene will follow. */
  more: boolean;
  skippable: boolean;
}

export interface QuestUpdateEvent extends BaseEvent {
  type: "quest_update";
  questId: number;
  questName: string;
  state: "accepted" | "progress" | "completed" | "abandoned";
  objective?: string | null;
}

export interface ChatEvent extends BaseEvent {
  type: "chat";
  channel: ChatChannel;
  sender: string;
  world: string | null;
  text: string;
}

export interface EmoteReceivedEvent extends BaseEvent {
  type: "emote_received";
  actor: string;
  emote: string;
  targeted: boolean;
}

export interface CombatStateEvent extends BaseEvent {
  type: "combat_state";
  inCombat: boolean;
}

/**
 * The body's "busy" state changed — whether it's occupied in something the
 * agent shouldn't be re-prompted to act through (a cutscene incl. silent video
 * stretches, gathering, crafting, an NPC event, zoning). Edge-triggered.
 * Consumers gate idle-initiative on this — "no events" ≠ "idle".
 */
export interface ActivityEvent extends BaseEvent {
  type: "activity";
  busy: boolean;
  kind: "cutscene" | "zoning" | "gathering" | "crafting" | "occupied" | null;
}

export interface HpChangedEvent extends BaseEvent {
  type: "hp_changed";
  hpPercent: number;
  inCombat: boolean;
}

/** The threat that triggered a DangerEvent. */
export interface Threat {
  name: string;
  kind: "monster" | "npc" | "player" | "object";
  distance: number;
  hostile: boolean;
}

export interface DangerEvent extends BaseEvent {
  type: "danger";
  reason: "hostile_in_range" | "combat_started" | "low_hp";
  threat: Threat | null;
  /** "alert" today (warning only); "fleeing" once the movement layer can auto-retreat. */
  response: "alert" | "fleeing";
}

export interface InventoryChangeEvent extends BaseEvent {
  type: "inventory_change";
  item: string;
  delta: number;
  reason: "loot" | "purchase" | "trade" | "vendor" | "other";
}

export interface CurrencyChangeEvent extends BaseEvent {
  type: "currency_change";
  currency: string;
  delta: number;
  newTotal: number;
}

export interface HousingEvent extends BaseEvent {
  type: "housing";
  event: "entered" | "exited" | "item_placed" | "item_removed";
  detail?: string | null;
}

export interface ErrorEvent extends BaseEvent {
  type: "error";
  code: string;
  message: string;
  context?: Record<string, unknown>;
}

/** Why the agent (or the plugin, on its behalf) is calling for a human. */
export type HelpReason = "stuck" | "danger" | "scared" | "lonely" | "confused" | "wants_coop" | "other";

export interface HelpRequestedEvent extends BaseEvent {
  type: "help_requested";
  reason: HelpReason;
  message?: string | null;
  /** Originating call_human id, or null if the plugin raised it autonomously. */
  commandId?: string | null;
}

export interface CommandAckEvent extends BaseEvent {
  type: "command_ack";
  commandId: string;
  status: "accepted" | "rejected" | "completed" | "failed";
  /**
   * Machine-readable reason, present on rejected/failed (allowed elsewhere):
   * "blocked_by_safety" (mode/matrix denial), "unknown_command",
   * "needs_human" (a request_mode widening only a human can grant), …
   */
  code?: string | null;
  /** Human-readable explanation. */
  detail?: string | null;
  /** Structured result payload (e.g. a query's answer); absent when nothing to return. */
  data?: Record<string, unknown> | null;
}

export type EgiEvent =
  | WelcomeEvent
  | ModeChangeEvent
  | DriverChangeEvent
  | ZoneChangeEvent
  | LocationEvent
  | EntityNearbyEvent
  | DialogueEvent
  | CutsceneEvent
  | QuestUpdateEvent
  | ChatEvent
  | EmoteReceivedEvent
  | CombatStateEvent
  | ActivityEvent
  | HpChangedEvent
  | DangerEvent
  | InventoryChangeEvent
  | CurrencyChangeEvent
  | HousingEvent
  | HelpRequestedEvent
  | ErrorEvent
  | CommandAckEvent;

export type EgiEventType = EgiEvent["type"];

// ----- Commands (agent → plugin) -----

interface BaseCommand {
  type: string;
  /** Client-generated id, echoed back in command_ack. */
  id: string;
}

/** First message after connecting. Not a command per se; uses the same channel. */
export interface HelloCommand {
  type: "hello";
  /** Optional id; not required for hello. */
  id?: string;
  secret: string;
  protocolVersion: number;
}

export type Target = { name: string } | { id: string };

export interface MoveToCommand extends BaseCommand {
  type: "move_to";
  x: number;
  y: number;
  z: number;
  zone: string;
}

export interface FollowCommand extends BaseCommand {
  type: "follow";
  target: Target;
  distance?: number;
}

export interface StopCommand extends BaseCommand {
  type: "stop";
}

export interface InteractCommand extends BaseCommand {
  type: "interact";
  target: Target;
}

export interface MenuSelectCommand extends BaseCommand {
  type: "menu_select";
  index: number;
}

export interface DismissDialogCommand extends BaseCommand {
  type: "dismiss_dialog";
}

export interface EmoteCommand extends BaseCommand {
  type: "emote";
  /** Emote name without leading slash, e.g. "wave". */
  emote: string;
  target?: Target | null;
}

export interface ChatSendCommand extends BaseCommand {
  type: "chat";
  channel: ChatSendChannel;
  text: string;
  /** Required for "tell". Form: "Name@World" for cross-world. */
  recipient?: string | null;
}

export interface PostureCommand extends BaseCommand {
  type: "posture";
  posture: "sit" | "stand" | "lie" | "jump";
  on?: { object: string } | null;
}

export interface QueryCommand extends BaseCommand {
  type: "query";
  /** `quests` is the only implemented value today (returns active quests via
   * command_ack.data). The others are reserved for upcoming producers. */
  what: "current_zone" | "nearby_npcs" | "inventory" | "equipped" | "currency" | "quests";
}

export interface RequestModeCommand extends BaseCommand {
  type: "request_mode";
  mode: Mode;
}

export interface CallHumanCommand extends BaseCommand {
  type: "call_human";
  reason: HelpReason;
  /** What the agent wants to say to the human. */
  message?: string | null;
}

export type EgiCommand =
  | MoveToCommand
  | FollowCommand
  | StopCommand
  | InteractCommand
  | MenuSelectCommand
  | DismissDialogCommand
  | EmoteCommand
  | ChatSendCommand
  | PostureCommand
  | QueryCommand
  | RequestModeCommand
  | CallHumanCommand;

export type EgiCommandType = EgiCommand["type"];

/** Anything that can be sent on the wire from agent to plugin. */
export type EgiOutbound = HelloCommand | EgiCommand;
