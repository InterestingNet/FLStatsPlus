using System;

namespace PvpStats.Types.Match.Timeline;

/// <summary>Who dealt damage to a non-player target (Rival Wings structure tracking).</summary>
public enum NpcDamageSource : byte {
    PlayerOnFoot = 0,
    PlayerInMech = 1,
    Npc = 2,
    YouOnFoot = 3,
    YouInMech = 4,
    /// <summary>a player firing a Steam Cannon</summary>
    PlayerCannon = 5,
    YouCannon = 6,
}

/// <summary>
/// FLStatsPlus: damage that one kind of source dealt to one non-player target (tower, core, minion...) during one minute
/// of a Rival Wings match. Only hits the game sent to your client (i.e. near you) are counted.
/// </summary>
public class NpcDamageBucket {
    public uint TargetId { get; set; }
    public uint TargetNameId { get; set; }
    public string TargetName { get; set; } = "";
    public uint TargetMaxHp { get; set; }
    public NpcDamageSource Source { get; set; }
    /// <summary>Chaser, Oppressor, Justice or Cannon when the hit came from one (by its action); empty otherwise.</summary>
    public string Machina { get; set; } = "";
    public int Minute { get; set; }
    public long Damage { get; set; }
    public int Hits { get; set; }
}

/// <summary>FLStatsPlus: a non-player target's HP % whenever it changed (used to tell which tower/core it was).</summary>
public class NpcHpSample {
    public DateTime Timestamp { get; set; }
    public uint TargetId { get; set; }
    public byte Percent { get; set; }
}
