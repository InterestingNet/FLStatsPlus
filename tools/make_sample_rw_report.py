#!/usr/bin/env python3
"""Generate a sample Rival Wings report (fake data) from the HTML template.

usage: python3 make_sample_rw_report.py <report_template.html> <out.html> [matches]

Builds on make_sample_report.py: takes its fake Frontline matches (players, combat logs) and turns
them into Rival Wings matches (two teams, cores/towers, mechs, mercs, mid supplies, alliances A-F).
"""
import json, os, random, sys
from datetime import datetime

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_sample_report as fl  # noqa: E402

RW_TEAMS = ["Falcons", "Ravens"]
MECHS = ["Chaser", "Oppressor", "Justice"]
SUPPLIES = ["Gobtank", "Ceruleum", "Gobbiejuice", "Gobcrate"]
SUPPLY_NAMES = {"Gobtank": "Gobtank", "Ceruleum": "Main Ceruleum Tank", "Gobbiejuice": "Gobbiejuice", "Gobcrate": "Gobcrate"}


def step_series(dur, start, end, n_steps):
    """Integrity going from start to end in uneven drops."""
    pts = [[0.0, float(start)]]
    if n_steps <= 0 or start == end:
        return pts
    cuts = sorted(random.uniform(60, dur - 5) for _ in range(n_steps))
    vals = sorted((random.uniform(end, start) for _ in range(n_steps - 1)), reverse=True) + [end]
    for t, v in zip(cuts, vals):
        pts.append([round(t, 1), float(round(v))])
    return pts


def convert(m, rnd):
    you = next((p for p in m["players"] if p["isYou"]), None)
    my_fl = you["team"] if you else "Maelstrom"
    other_fl = next(t for t in fl.TEAMS if t != my_fl)
    my_rw = rnd.choice(RW_TEAMS)
    op_rw = [t for t in RW_TEAMS if t != my_rw][0]
    keep = [p for p in m["players"] if p["team"] in (my_fl, other_fl)]
    for side in (my_fl, other_fl):
        for i, p in enumerate([p for p in keep if p["team"] == side]):
            p["alliance"] = min(5, i // 4)
    for p in keep:
        p["team"] = my_rw if p["team"] == my_fl else op_rw
        for k in ("occupations", "claimTimeSec", "maxBattleHigh"):
            p.pop(k, None)
        p["ceruleum"] = rnd.randint(0, 260)
        mt = {}
        if rnd.random() < .45:
            mech = rnd.choice(MECHS)
            mt[mech] = round(rnd.uniform(20, 240), 1)
            if rnd.random() < .3:
                mt[rnd.choice(MECHS)] = round(rnd.uniform(15, 120), 1)
        p["mechTimeSec"] = mt or None
    m["players"] = keep
    dur = m["durationSec"]
    won = rnd.random() < .5
    winner = my_rw if won else op_rw
    loser = op_rw if won else my_rw
    m["winner"] = winner
    m["mapName"], m["map"], m["mapType"] = rnd.choice([("Hidden Gorge", "HiddenGorge", "Rival Wings"), ("Astragalos", "Astragalos", "Rival Wings")])
    for k in ("teamPoints", "battleHigh", "wolfMarks", "seriesXP", "jobXP", "momentaryPointAdvantage", "momentaryPointDeficit",
              "battleHighVTimeSec", "battleHighSpike", "battleHighSpikeTimeSec"):
        m.pop(k, None)
    end = {winner: {"Core": rnd.randint(20, 100), "Tower1": rnd.choice([0, rnd.randint(0, 100)]), "Tower2": rnd.choice([0, 100])},
           loser: {"Core": 0, "Tower1": 0, "Tower2": 0}}
    teams = {}
    for t in RW_TEAMS:
        tm = {}
        for p in keep:
            if p["team"] == t and p["mechTimeSec"]:
                for k, v in p["mechTimeSec"].items():
                    tm[k] = round(tm.get(k, 0) + v, 1)
        teams[t] = dict(placement=0 if t == winner else 1, core=end[t]["Core"], tower1=end[t]["Tower1"], tower2=end[t]["Tower2"],
                        mercs=rnd.randint(0, 4), supplies={s: rnd.randint(0, 3) for s in SUPPLIES}, mechTimeSec=tm,
                        totalPoints=0, killPoints=0, deathPointLosses=0, occupationPoints=0, targetablePoints=0, dronePoints=0)
    m["teams"] = teams
    m["structures"] = {t: {s: step_series(dur, 100, end[t][s], rnd.randint(2, 6)) for s in ("Core", "Tower1", "Tower2")} for t in RW_TEAMS}
    mc = {}
    for t in RW_TEAMS:
        mc[t] = {}
        for mech in MECHS:
            pts, c, tt = [[0.0, 0.0]], 0, 30.0
            while tt < dur:
                c = max(0, min(6 if mech == "Chaser" else 3, c + rnd.choice([-1, 1, 1, 0])))
                pts.append([round(tt, 1), float(c)])
                tt += rnd.uniform(20, 70)
            mc[t][mech] = pts
    m["mechCounts"] = mc
    m["mercClaims"] = [dict(t=round(x, 1), team=rnd.choice(RW_TEAMS)) for x in sorted(rnd.uniform(120, dur - 10) for _ in range(rnd.randint(1, 4)))]
    m["midClaims"] = [dict(t=round(x, 1), team=rnd.choice(RW_TEAMS), kind=SUPPLY_NAMES[rnd.choice(SUPPLIES)])
                      for x in sorted(rnd.uniform(60, dur - 10) for _ in range(rnd.randint(2, 6)))]
    m["alliances"] = [dict(team=my_rw, alliance=a, soaring=rnd.randint(0, 20), ceruleumGenerated=rnd.randint(50, 600), ceruleumConsumed=rnd.randint(0, 500))
                      for a in range(6)]
    m["flyingHighSec"] = round(rnd.uniform(0, 180), 1) if rnd.random() < .5 else None
    if m.get("combat") is not None:
        # damage on structures seen near you, by source and minute
        nearby, tid = [], 4000
        mins = max(1, dur // 60)
        for t in RW_TEAMS:
            for s_, name, maxhp in (("Core", "Core", 1500000), ("Tower 1", "Tower", 600000), ("Tower 2", "Tower", 600000)):
                tid += 1
                label = None if (t == winner and s_ == "Tower 2") else f"{t} {s_}"
                for mi in range(mins):
                    for src, scale in (("foot", 1.0), ("mech", 2.2), ("mech", 1.5), ("cannon", .3), ("npc", .5)):
                        if rnd.random() < .35:
                            dmg = int(rnd.uniform(5000, 40000) * scale)
                            mach = rnd.choice(["Oppressor", "Oppressor", "Justice", "Chaser"]) if src == "mech" else None
                            nearby.append(dict(id=tid, name=name, maxHp=maxhp, structure=label, source=src, machina=mach, minute=mi, damage=dmg, hits=rnd.randint(2, 30)))
                            if t != my_rw and src != "npc" and rnd.random() < .3:
                                nearby.append(dict(id=tid, name=name, maxHp=maxhp, structure=label, source=src, machina=mach, you=True, minute=mi,
                                                   damage=int(dmg * .3), hits=rnd.randint(1, 6)))
                                m["combat"].append(dict(t=round(mi * 60 + rnd.uniform(0, 59), 1), dir="out", kind="action", id=29999,
                                                        name=({"Oppressor": "3000-tonze Missile", "Justice": "Double Rocket Punch", "Chaser": "Spin Crusher"}.get(mach) if src == "mech" else "Cannonfire" if src == "cannon" else "Blast Charge"), other=name, otherPlayer=False,
                                                        dmg=int(dmg * .3), mech=True if src == "mech" else None))
        for mi in range(mins):
            if rnd.random() < .5:
                nearby.append(dict(id=9000 + mi, name=rnd.choice(["Wind-up Viking", "Wind-up Magus", "Goblin Mercenary"]), maxHp=80000, source="foot", minute=mi, damage=rnd.randint(5000, 60000), hits=rnd.randint(3, 20)))
        m["nearbyNpc"] = nearby
        # some of your fights were against players piloting mechs, and some mechs hit you
        for c in m["combat"]:
            if c.get("otherPlayer") and c.get("dir") in ("out", "in") and rnd.random() < .12:
                c["otherMech"] = rnd.choice(["Oppressor", "Justice", "Chaser", "Oppressor"])
                if c["dir"] == "in":
                    c["name"] = {"Oppressor": "3000-tonze Missile", "Justice": "Mega Beam", "Chaser": "Laser X Sword"}[c["otherMech"]]
                    c["dmg"] = int((c.get("dmg") or 5000) * 3)
        m["combat"].sort(key=lambda c: c["t"])
    team_of = {f'{p["name"]} {p["world"]}': p["team"] for p in m["players"]}
    for c in m.get("combat") or []:
        if c.get("otherTeam"):
            c["otherTeam"] = team_of.get(c.get("other"), op_rw)
    if m.get("combatSummary"):
        for r in (m["combatSummary"].get("targets") or []) + (m["combatSummary"].get("sources") or []):
            if r.get("team"):
                r["team"] = team_of.get(r.get("name"), op_rw)
    return m


def main():
    tpl, out = sys.argv[1], sys.argv[2]
    n = int(sys.argv[3]) if len(sys.argv) > 3 else 40
    tmp = out + ".fl.html"
    sys.argv = [sys.argv[0], tpl, tmp, str(n)]
    fl.main()
    html = open(tmp, encoding="utf-8").read()
    os.remove(tmp)
    start = html.index('<script id="report-data" type="application/json">') + len('<script id="report-data" type="application/json">')
    end = html.index("</script>", start)
    data = json.loads(html[start:end])
    rnd = random.Random(7)
    data["game"] = "rw"
    data["matches"] = [convert(m, rnd) for m in data["matches"]]
    raw = json.dumps(data, separators=(",", ":")).replace("<", "\\u003c").replace(">", "\\u003e").replace("&", "\\u0026")
    open(out, "w", encoding="utf-8").write(html[:start] + raw + html[end:])
    print(f"wrote {out} ({len(data['matches'])} matches)")


if __name__ == "__main__":
    main()
