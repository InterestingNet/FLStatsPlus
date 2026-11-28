using LiteDB;
using PvpStats.Types.Event.RivalWings;
using System.Collections.Generic;

namespace PvpStats.Types.Match.Timeline;
public class RivalWingsMatchTimeline : PvpMatchTimeline {

    //polled
    public Dictionary<RivalWingsTeamName, Dictionary<RivalWingsStructure, List<StructureHealthEvent>>>? StructureHealths { get; set; }
    public Dictionary<RivalWingsTeamName, Dictionary<RivalWingsMech, List<MechCountEvent>>>? MechCounts { get; set; }
    public Dictionary<int, List<AllianceSoaringEvent>>? AllianceStacks { get; set; }

    //triggered
    public List<MercClaimEvent>? MercClaims { get; set; }
    public List<MidClaimEvent>? MidClaims { get; set; }

    /// <summary>FLStatsPlus: every hit you dealt / took, DoT/HoT ticks and kills/deaths. In memory only; stored packed.</summary>
    [BsonIgnore]
    public List<CombatLogEntry>? SelfCombatLog { get; set; }

    /// <summary>FLStatsPlus: your shield every time it changed.</summary>
    public List<ShieldSample>? SelfShield { get; set; }

    /// <summary>FLStatsPlus: <see cref="SelfCombatLog"/> as gzip-compressed JSON (see <see cref="CombatLogCodec"/>).</summary>
    public byte[]? SelfCombatLogPacked { get; set; }

    /// <summary>FLStatsPlus: damage on towers, cores and other non-players that your client saw, by source and minute.</summary>
    public List<NpcDamageBucket>? NearbyNpcDamage { get; set; }

    /// <summary>FLStatsPlus: HP % of those targets whenever it changed (to tell which tower/core each one is).</summary>
    public List<NpcHpSample>? NearbyNpcHp { get; set; }

    public void PackCombatLog() {
        if(SelfCombatLog != null) {
            SelfCombatLogPacked = CombatLogCodec.Pack(SelfCombatLog);
        }
    }

    public List<CombatLogEntry>? GetCombatLog() {
        if(SelfCombatLog == null && SelfCombatLogPacked != null) {
            SelfCombatLog = CombatLogCodec.Unpack(SelfCombatLogPacked);
        }
        return SelfCombatLog;
    }

    public RivalWingsMatchTimeline() : base() {

    }
}
