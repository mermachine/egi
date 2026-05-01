# Research notes — deferred

Questions we wanted to answer with primary sources, but deferred for later.
None of these block design decisions; they refine our risk picture before
phase 2 ships and outbound commands start to matter.

## Dalamud ban patterns & ToS triggers

**Why this matters:** the project depends on Dalamud, which is technically
prohibited by Square Enix's user agreement. Our working theory is that
enforcement is largely report-driven and targets behavior visible to
other players (combat automation, market manipulation, 24/7 farming),
not the existence of the Dalamud client itself. We want primary sources
for that theory before publishing the project broadly.

### Specific questions

1. **What does the current Square Enix User Agreement / ToS actually say**
   about third-party software? Quote the clauses. Find the canonical URL.
2. **Enforcement pattern.** Is detection technical, report-driven, or
   both? Has SE ever publicly acknowledged Dalamud specifically?
3. **Read-only plugin bans.** Are there documented cases of users banned
   for read-only Dalamud usage (chat bridges, market tools, gearset
   planners, ACT)? How prevalent in 2023–2026?
4. **Crafting / gathering bots.** Has there been ban activity around
   non-combat automation? This matters because much of phase 2's
   "embodiment" is closer to crafting-bot-shaped activity (input
   automation, but slow and non-economic) than to combat automation.
5. **Pathfinding / movement plugins.** vnavmesh, AutoHook, and similar
   non-combat-automation plugins — any reported ban activity?
6. **Recent ban waves (2023–2026).** Any large enforcement events
   targeting Dalamud users specifically? What patterns triggered them?
7. **Risk for `egi` specifically.** Given our parameters (read-only
   inspection, non-combat input commands at human pace, separate
   account, no economic disruption, no PvP, no duty queue), what does
   the available evidence suggest the actual risk is?

### Sources to look at

- Square Enix's official ToS / User Agreement / EULA (URL TBD)
- [Dalamud GitHub](https://github.com/goatcorp/Dalamud) — README, FAQ, issues
- [XIVLauncher GitHub](https://github.com/goatcorp/FFXIVQuickLauncher) — same
- The XIVLauncher Discord (gated, but its public FAQ may be linked)
- Reddit `/r/ffxiv` searches for: `dalamud ban`, `xivlauncher ban`,
  `vnavmesh ban`, `rotation solver ban`, `crafting bot ban`
- News articles on FFXIV ban waves

### Methodology

- Prefer primary sources (ToS quotes, official statements, ban-confirmation
  posts with screenshots) over rumor.
- Distinguish "I heard X" from "here is a thread where N users reported Y."
- Be honest about uncertainty; thin evidence stays thin in the writeup.
- Don't editorialize. Project owner is making her own risk decision; the
  researcher's job is to surface data.

### Output

When researched, write a `docs/tos-research.md` report with executive
summary at top, sections per numbered question, sources list, and an
"open questions / what we don't know" section.
