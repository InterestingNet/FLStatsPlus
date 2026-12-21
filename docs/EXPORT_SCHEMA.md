# FLStats Plus export schema (v1)

This one format is used by the HTML report (embedded in `<script id="report-data">`), the JSON export, and the `GetMatchJson` IPC. Field names are camelCase. Fields with no value are left out.

```jsonc
{
  "schema": 1,
  "plugin": "FLStats Plus 0.1.0.0",
  "generated": "2026-11-01T10:00:00Z",
  "mode": "match" | "history",
  "matches": [ Match, ... ],
  "open": { "match": "<id>" | "latest", "castT": 303.0 }   // optional: open this match (and select the cast at t) on load
}
```

## Match

| field | type | notes |
|---|---|---|
| id | string | LiteDB ObjectId |
| dutyStart, start | ISO time (UTC) | `start` = match start; every `t` below is seconds after it |
| durationSec | int | |
| map / mapName / mapType | string | e.g. `SealRock` / `Seal Rock` / `Seize` |
| screenshot | string? | Frontline results-scoreboard screenshot, HTML exports only: `data:image/png;base64,…` in one-match reports, `file:///…png` link in history reports |
| dataCenter, gameVersion, pluginVersion, localPlayer | string | `localPlayer` = "Name World" |
| favorite, tags | bool, string | |
| wolfMarks, seriesXP, jobXP | int | from the results screen (new in FLStats Plus) |
| battleHighVTimeSec, battleHighSpike, battleHighSpikeTimeSec, momentaryPointAdvantage, momentaryPointDeficit | number | values PvpStats pre-computes |
| teams | `{ "Maelstrom": Team, "Adders": Team, "Flames": Team }` | |
| players | Player[] | all players on the scoreboard (normally 72) |
| teamPoints | `{ team: [[t, points], ...] }` | team score over time |
| battleHigh | `[[t, battleHighPoints], ...]` | your Battle High points over time (Battle High V at 100) |
| selfShield | `[[t, shieldHp, percentOfMaxHp], ...]` | your shield every time it changed |
| combatSummary | CombatSummary | per-match rollup of your combat log |
| actions | `{ actionId: { name, recastSec, maxCharges, icon } }` | cooldown info for the ability timeline |
| combatGz | HTML history reports: `combat` as gzip-compressed JSON, base64-encoded (unpacked when the match is opened) |
| combat | CombatEntry[] | raw combat log (single-match reports, JSON exports, small history reports) |

**Team**: `placement` (0 = 1st), `totalPoints`, `killPoints`, `deathPointLosses`, `occupationPoints`, `targetablePoints` (ice / tomeliths), `dronePoints`.

**Player**: `name`, `world`, `job` (e.g. `MCH`), `role` (`TANK`, `HEALER`, `MELEE`, `RANGED`, `CASTER`), `team`, `alliance` (0–2 = A–C), `isYou`, `kills`, `deaths`, `assists`, `damageDealt`, `damageToPCs`, `damageToOther`, `damageTaken`, `hpRestored`, `special`, `occupations`, `claimTimeSec` (Worqor Chirteh), `maxBattleHigh` (0–5).

## CombatEntry

| field | notes |
|---|---|
| t | seconds after match start |
| dir | `out` = you hit someone, `in` = someone hit you, `self` = you on yourself |
| kind | `action`, `dot`, `hot`, `reflect` (damage your status, e.g. Chiten, sent back onto an attacker; `dir` is `out`), `death` (`death` + `out` = you killed `other`; `death` + `in` = `other` killed you) |
| id, name, icon | Action id/name/icon; for DoT and HoT ticks these are the Status's |
| pet | true if your pet or summon did it |
| other, otherPlayer, otherJob, otherTeam | the other party ("Name World" for players) |
| otherHp, otherMaxHp | the other party's HP when the packet arrived (before the hit) |
| dmg, heal, mpDrain, mpGain | amounts. `dmg` is total damage **including** damage absorbed by shields (matches the scoreboard) |
| shield | part of `dmg` that hit a shield (accurate to ~1% of the victim's max HP) |
| crit, dh, blocked, parried, miss, invuln | hit flags |
| statusApplied, statusResisted | number of status effects the action applied or that were resisted |
| kb | this hit was the killing blow |
| seq | server effect sequence number. Every target one cast hit shares it, so it is how AoE hits are grouped into a single cast |
| lifesteal, via | heal produced by your own status: lifesteal off your hits, or a heal when hit. `via` = your active heal-producing statuses, e.g. "Bloodbath + Chiten" |
| selfHp, selfMaxHp | your HP / max HP right before a heal on you (overheal) |
| statuses | status IDs this hit applied (used to link DoT/HoT ticks to the cast) |
| castT | for DoT/HoT ticks: the time `t` of the cast this tick is credited to |
| x, z | your position when the event arrived |

## CombatSummary

`dealt`, `taken`, `selfSkills`: SkillRow[] (`name`, `kind`, `icon`, `hits`, `damage`, `heal`, `crits`, `directHits`, `maxHit`, `killingBlows`).
`targets`, `sources`: OtherRow[] (`name`, `job`, `team`, `hits`, `damage`, `heal`, `killingBlows`).
`kills`, `deaths`: ints.
`healSelf`, `healToOthers`, `healReceived`, `overheal`, `healSources` (`[{source, hits, total, overheal, crits}]`): healing totals.
`shieldGained`, `shieldAbsorbedOnYou`, `shieldExpired`: your shield totals. `shieldSources`: `[{source, times, total, biggest}]`. `reflected`, `reflectHits`, `reflectKills`: damage your statuses (e.g. Chiten) sent back.
`topCasts`: your 15 biggest casts by `total`: `t`, `id`, `name`, `targets`, `damage` (direct), `ticks`, `tickDamage`, `tickHeal`, `lastTickT`, `total` (direct + ticks), `heal`, `crits`, `kills`, `x`, `z`, `hits[]` (`other`, `job`, `team`, `dmg`, `ticks`, `tickDmg`, `tickHeal`, `heal`, `crit`, `dh`, `kb`).
Rows in `dealt` also carry `casts`, `maxTargets`, `bestCast` (direct + ticks) and `tickDamage`.


## Rival Wings

Rival Wings exports use the same layout with `"game": "rw"` on the report (Frontline reports have `"game": "fl"`).
Files are named `RW_…` (Frontline: `FL_…`) and go to the same export folder.

Extra match fields: `winner`, `flyingHighSec`, `flags` (numbers the game reported unreliably), `alliances`
(your team's alliances A–F: `soaring`, `ceruleumGenerated`, `ceruleumConsumed`), `structures` (team → Core/Tower1/Tower2 →
`[[seconds, integrity %]]`), `mechCounts` (team → Chaser/Oppressor/Justice → `[[seconds, count]]`), `mercClaims` and
`midClaims` (`{t, team, kind}`).

Extra team fields: `core`, `tower1`, `tower2`, `mercs`, `supplies` (Gobtank/Ceruleum/Gobbiejuice/Gobcrate), `mechTimeSec`.
`placement` is 0 for the winner and 1 for the loser.

Extra player fields: `ceruleum`, `mechTimeSec` (mech → seconds piloted).

`nearbyNpc`: damage on towers, cores and other non-player targets that your game was sent (so mostly near you), one row per
target / source / minute: `{id, name, maxHp, structure, source: foot|mech|npc, you, minute, damage, hits}`. `structure`
(e.g. "Ravens Tower 1") is filled in when the target's HP % matched that structure's integrity. Combat log rows have
`mech: true` for hits you made while piloting a mech.
Combat log rows also have `otherMech` (`Chaser`, `Oppressor`, `Justice`, or `Mech` when the type couldn't be told) when the
player you hit, or who hit you, was piloting a machina.
