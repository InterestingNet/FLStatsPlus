using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Lumina.Excel.Sheets;
using PvpStats.Types.ClientStruct.Action;
using PvpStats.Types.Match.Timeline;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using GameObjectId = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectId;
using CSStatusManager = FFXIVClientStructs.FFXIV.Client.Game.StatusManager;

namespace PvpStats.Managers.Game;

/// <summary>
/// Records every hit the local player deals and receives during a Frontline match:
/// actions (with crit / direct hit / block / parry flags), DoT and HoT ticks, and deaths.
/// Only events where the local player (or their pet) is the source or the target are kept.
/// Hooks are the same functions PvpStats' Crystalline Conflict tracker uses.
///
/// Performance: these hooks fire for every hit/tick/status event of every player and NPC in range.
/// Each detour first decides relevance with plain integer compares on raw game memory (your entity id,
/// your pets' ids, the target ids in the packet) and returns immediately for everything else, so the
/// cost of an event that isn't yours is a few nanoseconds and no allocations. Object lookups, name
/// strings and Excel lookups only happen for events that involve you, and are cached per match.
/// </summary>
internal unsafe class FrontlineCombatLogger : IDisposable {

    private readonly Plugin _plugin;
    private readonly object _lock = new();
    private List<CombatLogEntry>? _sink;
    private List<ShieldSample>? _shieldSink;
    private int _lastShield = -1;
    private readonly Dictionary<uint, (string Name, uint Icon)> _actionCache = [];
    private readonly Dictionary<uint, (string Name, uint Icon)> _statusCache = [];

    private readonly Hook<ActionEffectHandler.Delegates.Receive>? _actionEffectHook;

    private delegate void ProcessPacketActorControlDelegate(uint entityId, uint type, uint p1, uint p2, uint p3, uint p4, uint p5, uint p6, uint p7, uint p8, ulong targetEntityId, byte flag);
    [Signature("E8 ?? ?? ?? ?? 0F B7 0B 83 E9 64", DetourName = nameof(ActorControlDetour))]
    private readonly Hook<ProcessPacketActorControlDelegate> _actorControlHook = null!;

    // Sent after a hit resolves: the target's HP / shield after the effect, tagged with the action's sequence number.
    private delegate void ProcessPacketEffectResultDelegate(uint targetId, IntPtr data, byte isReplay);
    [Signature("48 8B C4 44 88 40 18 89 48 08", DetourName = nameof(EffectResultDetour))]
    private readonly Hook<ProcessPacketEffectResultDelegate> _effectResultHook = null!;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    private struct EffectResultHeader {
        public uint Unknown1;
        public uint RelatedActionSequence;
        public uint ActorId;
        public uint CurrentHp;
        public uint MaxHp;
        public ushort CurrentMp;
        public ushort Unknown3;
        public byte DamageShield;   // % of max HP
        public byte EffectCount;
    }

    // hits on shielded players waiting for their effect result, keyed by (victim id, action sequence)
    private readonly Dictionary<(uint Target, uint Seq), CombatLogEntry> _pendingShield = [];

    private delegate void ProcessHoTDoTDelegate(IntPtr targetStatusManager, IntPtr targetObj, uint statusId, uint kind, int amount, uint sourceEntityId, int beneficial);
    [Signature("48 8B C4 48 89 58 ?? 48 89 68 ?? 48 89 70 ?? 57 41 54 41 56 48 83 EC ?? 4C 89 78", DetourName = nameof(HoTDoTDetour))]
    private readonly Hook<ProcessHoTDoTDelegate> _hotDotHook = null!;

    public bool IsActive => _sink != null;

    // ── Rival Wings: damage on non-player targets near you, by who dealt it ──
    private List<NpcDamageBucket>? _npcSink;
    private List<NpcHpSample>? _npcHpSink;
    private DateTime _npcStart;
    private readonly Dictionary<(uint Target, NpcDamageSource Source, string Machina, int Minute), NpcDamageBucket> _npcBuckets = [];

    // Rival Wings machina actions (Lodestone / Hidden Gorge guide) → which machina fired them
    private static readonly Dictionary<string, string> MachinaActions = new(StringComparer.OrdinalIgnoreCase) {
        ["Spin Crusher"] = "Chaser", ["Laser X Sword"] = "Chaser", ["Optical Sight"] = "Chaser",
        ["Steam Release"] = "Oppressor", ["3000-tonze Missile"] = "Oppressor",
        ["Flarethrower"] = "Justice", ["Double Rocket Punch"] = "Justice", ["Mega Beam"] = "Justice",
        ["Cannonfire"] = "Cannon",
    };
    private readonly Dictionary<uint, string> _machinaOf = [];
    // model id → machina, learned whenever a player in a machina uses one of its actions
    private readonly Dictionary<int, string> _mechModels = [];

    /// <summary>Which machina this player is piloting right now (null when on foot).</summary>
    private string? MechOf(IGameObject? obj) {
        if(obj is not IPlayerCharacter || obj.Address == IntPtr.Zero) return null;
        var model = ((Character*)obj.Address)->ModelContainer.ModelCharaId;
        if(model == 0) return null;
        return _mechModels.GetValueOrDefault(model) ?? "Mech";
    }

    /// <summary>"Chaser", "Oppressor", "Justice", "Cannon" or "" for a normal action.</summary>
    private string MachinaOf(uint actionId) {
        if(!_machinaOf.TryGetValue(actionId, out var m)) {
            m = MachinaActions.GetValueOrDefault(ActionInfo(actionId).Name) ?? "";
            _machinaOf[actionId] = m;
        }
        return m;
    }
    private sealed record NpcInfo(uint NameId, string Name, uint MaxHp);
    // entity id → NPC info, or null for players / pets / anything we don't track
    private readonly Dictionary<uint, NpcInfo?> _npcInfo = [];
    private readonly Dictionary<uint, byte> _npcLastPct = [];
    // hard limits so a very long or very busy match can't grow the saved data without bound
    private const int MaxNpcBuckets = 20000;
    private const int MaxNpcHpSamples = 20000;

    /// <summary>Also record every hit on non-player targets the game sends you (Rival Wings). Call after <see cref="Start"/>.</summary>
    public void StartNpcTracking(List<NpcDamageBucket> sink, List<NpcHpSample> hpSink) {
        lock(_lock) {
            _npcBuckets.Clear();
            _npcInfo.Clear();
            _npcLastPct.Clear();
            _mechModels.Clear();
            _npcStart = DateTime.UtcNow;
            _npcSink = sink;
            _npcHpSink = hpSink;
        }
    }

    // cached per match (game thread only)
    private uint _localId;
    private readonly HashSet<uint> _petIds = [];
    private readonly Dictionary<uint, string> _nameCache = [];

    // overhead meter
    private long _hookTicks, _hookCalls, _recorded;
    private int _peakCount;
    private DateTime _startedAt;
    /// <summary>Human-readable overhead summary for the current/last match.</summary>
    public string OverheadSummary { get; private set; } = "No Frontline match recorded yet this session.";

    public FrontlineCombatLogger(Plugin plugin) {
        _plugin = plugin;
        _plugin.InteropProvider.InitializeFromAttributes(this);
        _actionEffectHook = _plugin.InteropProvider.HookFromAddress<ActionEffectHandler.Delegates.Receive>(
            ActionEffectHandler.MemberFunctionPointers.Receive, ActionEffectDetour);
        _actionEffectHook.Enable();
        _actorControlHook.Enable();
        _hotDotHook.Enable();
        _effectResultHook.Enable();
    }

    public void Dispose() {
        _actionEffectHook?.Dispose();
        _actorControlHook?.Dispose();
        _hotDotHook?.Dispose();
        _effectResultHook?.Dispose();
    }

    /// <summary>Begin writing entries into <paramref name="sink"/>.</summary>
    public void Start(List<CombatLogEntry> sink, List<ShieldSample>? shieldSink = null) {
        lock(_lock) {
            _shieldSink = shieldSink;
            _lastShield = -1;
            _localId = 0; // resolved lazily on the game thread
            _petIds.Clear();
            _nameCache.Clear();
            _pendingShield.Clear();
            _hookTicks = _hookCalls = _recorded = _anonTicks = 0;
            _startedAt = DateTime.UtcNow;
            _sink = sink;
        }
    }

    /// <summary>Stop recording. Call on the game thread before the match is saved.</summary>
    public void Stop() {
        lock(_lock) {
            if(_sink != null) {
                _peakCount = _sink.Count;
                var ms = _hookTicks * 1000.0 / Stopwatch.Frequency;
                var minutes = Math.Max((DateTime.UtcNow - _startedAt).TotalMinutes, 1 / 60.0);
                OverheadSummary = $"Last match: {_recorded:N0} events recorded from {_hookCalls:N0} game events seen; " +
                    $"total time in combat-log hooks {ms:N1} ms over {minutes:N1} min (≈{ms / (minutes * 60 * 60):N3} ms per frame at 60 fps). " +
                    $"Ticks without a status/source that were worked out: {_anonTicks:N0}.";
                Plugin.Log2.Information($"[FLStatsPlus] combat log overhead: {OverheadSummary}");
            }
            _sink = null;
            _shieldSink = null;
            _npcSink = null;
            _npcHpSink = null;
        }
    }

    /// <summary>
    /// Call every frame during a match. Records your shield only when it changes, reading two numbers straight from
    /// game memory (no object wrappers, no allocations on unchanged frames).
    /// </summary>
    public void SampleSelfShield() {
        if(_shieldSink == null) return;
        var me = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.GetLocalPlayer();
        if(me == null) return;
        var ch = (Character*)me;
        int pct = ch->ShieldValue;
        if(pct == _lastShield) return;
        _lastShield = pct;
        lock(_lock) {
            _shieldSink?.Add(new ShieldSample { Timestamp = DateTime.UtcNow, Percent = (byte)pct, MaxHp = ch->MaxHealth });
        }
    }

    /// <summary>
    /// Adds the damage of one action packet to the per-target buckets when it hit non-player targets.
    /// Cheap for everything else: one dictionary lookup per target id.
    /// </summary>
    private void TrackNpcHits(bool casterIsSelf, Character* casterPtr, ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects, GameObjectId* targetIds) {
        NpcDamageSource? source = null;
        string machina = "";
        for(var i = 0; i < header->NumTargets; i++) {
            var targetId = (uint)(targetIds[i] & uint.MaxValue);
            if(!_npcInfo.TryGetValue(targetId, out var info)) {
                var obj = _plugin.ObjectTable.SearchByEntityId(targetId);
                if(obj == null) continue; // not loaded yet: try again on the next hit
                info = ResolveNpc(obj);
                _npcInfo[targetId] = info;
            }
            if(info == null) continue;
            long dmg = 0;
            for(var j = 0; j < 8; j++) {
                ref var fx = ref effects[i].Effects[j];
                if(fx.Type is not ((byte)ActionEffectType.Damage or (byte)ActionEffectType.BlockedDamage or (byte)ActionEffectType.ParriedDamage)) continue;
                if((fx.Param4 & 0x80) == 0x80) continue; // reflected back onto the caster
                uint amount = fx.Value;
                if((fx.Param4 & 0x40) == 0x40) amount += (uint)fx.Param3 << 16;
                dmg += amount;
            }
            if(dmg == 0) continue;
            if(source == null) {
                machina = MachinaOf(header->SpellId);
                source = CasterSource(casterIsSelf, casterPtr, machina);
            }
            int minute = (int)((DateTime.UtcNow - _npcStart).TotalMinutes);
            var key = (targetId, source.Value, machina, minute);
            lock(_lock) {
                if(_npcSink == null) return;
                if(!_npcBuckets.TryGetValue(key, out var b)) {
                    if(_npcBuckets.Count >= MaxNpcBuckets) return;
                    b = new NpcDamageBucket { TargetId = targetId, TargetNameId = info.NameId, TargetName = info.Name, TargetMaxHp = info.MaxHp, Source = source.Value, Machina = machina, Minute = minute };
                    _npcBuckets[key] = b;
                    _npcSink.Add(b);
                }
                b.Damage += dmg;
                b.Hits++;
            }
        }
    }

    private static NpcDamageSource CasterSource(bool casterIsSelf, Character* casterPtr, string machina) {
        bool cannon = machina == "Cannon";
        if(casterPtr == null) {
            if(cannon) return casterIsSelf ? NpcDamageSource.YouCannon : NpcDamageSource.PlayerCannon;
            return casterIsSelf ? NpcDamageSource.YouOnFoot : NpcDamageSource.Npc;
        }
        var go = (CSGameObject*)casterPtr;
        bool player = go->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc;
        // a player's pet counts as that player on foot
        bool pet = !player && go->OwnerId != 0xE0000000 && go->OwnerId != 0;
        if(cannon && (player || casterIsSelf)) return casterIsSelf ? NpcDamageSource.YouCannon : NpcDamageSource.PlayerCannon;
        // a machina action says which mech; otherwise piloting a mech shows as a changed model
        bool mech = (player || casterIsSelf) && (machina.Length > 0 || casterPtr->ModelContainer.ModelCharaId != 0);
        if(casterIsSelf) return mech ? NpcDamageSource.YouInMech : NpcDamageSource.YouOnFoot;
        if(player) return mech ? NpcDamageSource.PlayerInMech : NpcDamageSource.PlayerOnFoot;
        return pet ? NpcDamageSource.PlayerOnFoot : NpcDamageSource.Npc;
    }

    /// <summary>NPC info for a battle NPC that isn't someone's pet; null for players and everything else.</summary>
    private static NpcInfo? ResolveNpc(IGameObject obj) {
        if(obj is not IBattleNpc npc) return null;
        if(npc.OwnerId != 0xE0000000 && npc.OwnerId != 0) return null;
        return new NpcInfo(npc.NameId, npc.Name.TextValue, npc.MaxHp);
    }

    private void SampleNpcHp(uint targetId, byte pct) {
        if(_npcLastPct.TryGetValue(targetId, out var last) && last == pct) return;
        _npcLastPct[targetId] = pct;
        lock(_lock) {
            if(_npcHpSink == null || _npcHpSink.Count >= MaxNpcHpSamples) return;
            _npcHpSink.Add(new NpcHpSample { Timestamp = DateTime.UtcNow, TargetId = targetId, Percent = pct });
        }
    }

    /// <summary>True when you're piloting a mech (your model is replaced).</summary>
    private static bool SelfInMech() {
        var me = (Character*)FFXIVClientStructs.FFXIV.Client.Game.Control.Control.GetLocalPlayer();
        return me != null && me->ModelContainer.ModelCharaId != 0;
    }

    /// <summary>Your entity id; resolved once per match on the game thread.</summary>
    private uint ResolveLocalId() {
        if(_localId == 0) {
            _localId = _plugin.ObjectTable.LocalPlayer?.EntityId ?? 0;
        }
        return _localId;
    }

    private void Add(CombatLogEntry entry) {
        SetPosition(entry);
        lock(_lock) {
            _sink?.Add(entry);
            _recorded++;
        }
    }

    private void SetPosition(CombatLogEntry entry) {
        var me = _plugin.ObjectTable.LocalPlayer;
        if(me != null) {
            entry.SelfX = me.Position.X;
            entry.SelfZ = me.Position.Z;
            if(entry.Heal > 0 && entry.Direction != CombatDirection.Dealt) {
                entry.SelfHp = me.CurrentHp;
                entry.SelfMaxHp = me.MaxHp;
            }
        }
    }

    // your statuses that make heals happen on their own (lifesteal, heal when hit)
    private static readonly string[] HealProcStatusNames = ["Bloodbath", "Chiten"];

    /// <summary>Names of your active heal-producing statuses, e.g. "Bloodbath + Chiten", or null.</summary>
    private string? ActiveProcStatuses() {
        var me = _plugin.ObjectTable.LocalPlayer;
        if(me == null) return null;
        List<string>? found = null;
        foreach(var st in me.StatusList) {
            if(st.StatusId == 0) continue;
            var name = StatusInfo(st.StatusId).Name;
            if(Array.IndexOf(HealProcStatusNames, name) >= 0 && (found == null || !found.Contains(name))) (found ??= []).Add(name);
        }
        return found == null ? null : string.Join(" + ", found);
    }

    private uint LocalId => _localId;

    /// <summary>Returns true if the object is the local player or one of their pets.</summary>
    private bool IsSelf(IGameObject? obj, out bool isPet) {
        isPet = false;
        var local = LocalId;
        if(obj == null || local == 0) return false;
        if(obj.EntityId == local) return true;
        if(obj.OwnerId == local) {
            isPet = true;
            return true;
        }
        return false;
    }

    private string Describe(IGameObject? obj) {
        if(obj == null) return "Unknown";
        if(_nameCache.TryGetValue(obj.EntityId, out var name)) return name;
        name = obj is IPlayerCharacter pc ? $"{pc.Name} {pc.HomeWorld.Value.Name}" : obj.Name.TextValue;
        _nameCache[obj.EntityId] = name;
        return name;
    }

    private (string Name, uint Icon) ActionInfo(uint id) {
        if(!_actionCache.TryGetValue(id, out var info)) {
            var row = _plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id);
            info = row is null ? ($"Action #{id}", 0u)
                : (row.Value.ActionCategory.RowId == 1 ? "Auto-attack" : row.Value.Name.ExtractText(), (uint)row.Value.Icon);
            _actionCache[id] = info;
        }
        return info;
    }

    // statuses known to tick (seen with an id), and per-status "is this a damage/heal over time effect" from its description
    private readonly HashSet<uint> _tickingStatuses = [];
    private int _anonTicks;
    private readonly Dictionary<uint, (bool Dot, bool Hot)> _overTime = [];

    private (bool Dot, bool Hot) OverTimeKind(uint statusId) {
        if(!_overTime.TryGetValue(statusId, out var v)) {
            var row = _plugin.DataManager.GetExcelSheet<Status>().GetRowOrDefault(statusId);
            var text = row is null ? "" : (row.Value.Description.ExtractText() + " " + row.Value.Name.ExtractText()).ToLowerInvariant();
            v = (text.Contains("damage over time"), text.Contains("hp over time") || text.Contains("regenerating") || text.Contains("regen"));
            _overTime[statusId] = v;
        }
        return v;
    }

    /// <summary>
    /// A tick without a status id and/or source: look through the target's statuses for over-time effects that could
    /// have caused it. Returns false when the tick has nothing to do with you. <paramref name="combined"/> is set when
    /// several players' effects could share the tick (it's then credited to the most likely one, you first).
    /// </summary>
    private bool ResolveAnonymousTick(IntPtr statusManager, ref uint statusId, ref uint sourceId, bool damage, uint local, bool targetIsSelf, out bool combined) {
        combined = false;
        if(statusManager == IntPtr.Zero) return false;
        var sm = (CSStatusManager*)statusManager;
        uint firstStatus = 0, firstSource = 0, mineStatus = 0;
        int candidates = 0;
        var sources = 0u;
        bool multipleSources = false;
        for(var i = 0; i < 60; i++) {
            var st = sm->Status[i];
            if(st.StatusId == 0) continue;
            if(statusId != 0 && st.StatusId != statusId) continue;
            uint src = st.SourceObject.ObjectId;
            if(sourceId is not (0 or 0xE0000000) && src != sourceId) continue;
            if(statusId == 0) {
                var ot = OverTimeKind(st.StatusId);
                if(!(damage ? ot.Dot : ot.Hot) && !_tickingStatuses.Contains(st.StatusId)) continue;
            }
            candidates++;
            if(candidates == 1) { firstStatus = st.StatusId; firstSource = src; sources = src; } else if(src != sources) multipleSources = true;
            if(mineStatus == 0 && (src == local || _petIds.Contains(src))) mineStatus = st.StatusId;
        }
        if(candidates == 0) {
            // nothing to go on: still count damage/healing you received, so your totals stay right
            if(!targetIsSelf) return false;
            combined = statusId == 0;
            return true;
        }
        combined = candidates > 1 && statusId == 0;
        if(mineStatus != 0 && !targetIsSelf) {
            statusId = mineStatus;
            sourceId = local;
            combined |= multipleSources;
            return true;
        }
        if(!targetIsSelf) return false;
        statusId = firstStatus;
        sourceId = firstSource;
        return true;
    }

    private (string Name, uint Icon) StatusInfo(uint id) {
        if(!_statusCache.TryGetValue(id, out var info)) {
            var row = _plugin.DataManager.GetExcelSheet<Status>().GetRowOrDefault(id);
            info = row is null ? ($"Status #{id}", 0u) : (row.Value.Name.ExtractText(), row.Value.Icon);
            _statusCache[id] = info;
        }
        return info;
    }

    /// <summary>Attribute pets/summons to their owning player.</summary>
    private IGameObject? ResolveOwner(IGameObject? obj) {
        if(obj != null && obj is not IPlayerCharacter && obj.OwnerId != 0 && obj.OwnerId != 0xE0000000) {
            var owner = _plugin.ObjectTable.SearchByEntityId(obj.OwnerId);
            if(owner is IPlayerCharacter) return owner;
        }
        return obj;
    }

    private void FillOther(CombatLogEntry e, IGameObject? other) {
        e.Other = Describe(other);
        e.OtherIsPlayer = other is IPlayerCharacter;
        if(other is IBattleChara bc) {
            e.OtherClassJobId = bc.ClassJob.RowId;
            e.OtherHpBefore = bc.CurrentHp;
            e.OtherMaxHp = bc.MaxHp;
        }
    }

    private void ActionEffectDetour(uint casterEntityId, Character* casterPtr, Vector3* targetPos,
        ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects, GameObjectId* targetIds) {
        long t0 = 0;
        try {
            if(_sink == null) return;
            t0 = Stopwatch.GetTimestamp();
            _hookCalls++;
            // ── fast path: integer compares only ──
            var local = ResolveLocalId();
            if(local == 0) return;
            uint ownerId = casterPtr != null ? ((CSGameObject*)casterPtr)->OwnerId : 0;
            bool fromPet = casterEntityId != local && (ownerId == local || _petIds.Contains(casterEntityId));
            bool casterIsSelf = casterEntityId == local || fromPet;
            if(fromPet) _petIds.Add(casterEntityId);
            if(_npcSink != null) {
                // learn what each machina model looks like from the actions its pilots use
                if(casterPtr != null && MachinaOf(header->SpellId) is "Chaser" or "Oppressor" or "Justice") {
                    var model = casterPtr->ModelContainer.ModelCharaId;
                    if(model != 0) _mechModels[model] = MachinaOf(header->SpellId);
                }
                TrackNpcHits(casterIsSelf, casterPtr, header, effects, targetIds);
            }
            if(!casterIsSelf) {
                bool hitsMe = false;
                for(var i = 0; i < header->NumTargets; i++) {
                    if((uint)(targetIds[i] & uint.MaxValue) == local) { hitsMe = true; break; }
                }
                if(!hitsMe) return;
            }
            // ── slow path: only for events that involve you ──
            var caster = casterPtr != null ? _plugin.ObjectTable.CreateObjectReference((nint)casterPtr) : _plugin.ObjectTable.SearchByEntityId(casterEntityId);
            var now = DateTime.UtcNow;
            uint actionId = header->SpellId;
            var info = ActionInfo(actionId);

            bool inMech = casterIsSelf && _npcSink != null && (MachinaOf(header->SpellId) is "Chaser" or "Oppressor" or "Justice" || SelfInMech());
            for(var i = 0; i < header->NumTargets; i++) {
                var targetId = (uint)(targetIds[i] & uint.MaxValue);
                bool targetIsSelf = targetId == local;
                if(!casterIsSelf && !targetIsSelf) continue;
                var target = targetIsSelf ? _plugin.ObjectTable.LocalPlayer : _plugin.ObjectTable.SearchByEntityId(targetId);

                var entry = new CombatLogEntry {
                    Timestamp = now,
                    Kind = CombatEntryKind.Action,
                    ActionId = actionId,
                    ActionName = info.Name,
                    Icon = info.Icon,
                    FromPet = fromPet,
                    GlobalSequence = header->GlobalSequence,
                    InMech = inMech,
                    Direction = casterIsSelf && targetIsSelf ? CombatDirection.Self
                        : casterIsSelf ? CombatDirection.Dealt : CombatDirection.Taken,
                };
                FillOther(entry, casterIsSelf ? target : ResolveOwner(caster));
                if(_npcSink != null && !(casterIsSelf && targetIsSelf)) {
                    // Rival Wings: was the player you hit / who hit you in a machina?
                    if(casterIsSelf) {
                        entry.OtherMech = MechOf(target);
                    } else {
                        var m = MachinaOf(actionId);
                        entry.OtherMech = m is "Chaser" or "Oppressor" or "Justice" ? m : MechOf(caster);
                    }
                }

                bool any = false, hadDamage = false;
                // a heal on you inside an enemy's hit is yours (e.g. Bloodbath with Chiten), not the enemy healing you
                bool hostileHitOnMe = false;
                if(!casterIsSelf && targetIsSelf) {
                    for(var k = 0; k < 8; k++) {
                        ref var pre = ref effects[i].Effects[k];
                        if(pre.Type is (byte)ActionEffectType.Damage or (byte)ActionEffectType.BlockedDamage or (byte)ActionEffectType.ParriedDamage
                            && (pre.Param4 & 0x80) == 0) {
                            hostileHitOnMe = true;
                            break;
                        }
                    }
                }
                CombatLogEntry? selfProc = null;
                for(var j = 0; j < 8; j++) {
                    ref var fx = ref effects[i].Effects[j];
                    if(fx.Type == 0) continue;
                    uint amount = fx.Value;
                    if((fx.Param4 & 0x40) == 0x40) {
                        amount += (uint)fx.Param3 << 16;
                    }
                    // reflected effects (lifesteal, Chiten...) land on the caster, not the target
                    bool reflected = (fx.Param4 & 0x80) == 0x80;
                    var e = entry;
                    if(reflected) {
                        if(!casterIsSelf && !targetIsSelf) continue;
                        // reflected onto the caster: re-express relative to the local player
                        if(casterIsSelf) {
                            e = Clone(entry, CombatDirection.Self);
                        } else if(fx.Type is (byte)ActionEffectType.Damage or (byte)ActionEffectType.BlockedDamage or (byte)ActionEffectType.ParriedDamage) {
                            // someone hit you and took damage back from your status (Chiten etc.): that's your damage dealt
                            e = ReflectEntry(entry, header->GlobalSequence);
                        } else {
                            continue; // the attacker's own lifesteal / heals off of you are not your stat
                        }
                    } else if(hostileHitOnMe && fx.Type == (byte)ActionEffectType.Heal) {
                        selfProc ??= SelfProcEntry(entry, header->GlobalSequence);
                        e = selfProc;
                    }
                    switch((ActionEffectType)fx.Type) {
                        case ActionEffectType.Miss:
                            e.Missed = true; any = true; break;
                        case ActionEffectType.Damage:
                        case ActionEffectType.BlockedDamage:
                        case ActionEffectType.ParriedDamage:
                            e.Damage += amount;
                            if(!reflected) hadDamage = true;
                            e.Crit |= (fx.Param0 & 0x20) == 0x20;
                            e.DirectHit |= (fx.Param0 & 0x40) == 0x40;
                            e.DamageType = (byte)(fx.Param1 & 0xF);
                            e.Blocked |= fx.Type == (byte)ActionEffectType.BlockedDamage;
                            e.Parried |= fx.Type == (byte)ActionEffectType.ParriedDamage;
                            any = true; break;
                        case ActionEffectType.Heal:
                            e.Heal += amount;
                            e.Crit |= (fx.Param1 & 0x20) == 0x20;
                            if(reflected && e != entry && e.Direction == CombatDirection.Self) {
                                // lifesteal off your own hit
                                e.Lifesteal = true;
                                e.Via ??= ActiveProcStatuses();
                            }
                            any = true; break;
                        case ActionEffectType.MpLoss:
                            e.MpDrain += amount; any = true; break;
                        case ActionEffectType.MpGain:
                            e.MpGain += amount; any = true; break;
                        case ActionEffectType.Invulnerable:
                        case ActionEffectType.PartialInvulnerable:
                            e.Invulnerable = true; any = true; break;
                        case ActionEffectType.ApplyStatusEffectTarget:
                            e.StatusesApplied++;
                            (e.AppliedStatusIds ??= []).Add(fx.Value);
                            any = true; break;
                        case ActionEffectType.ApplyStatusEffectSource:
                            // self-buffs such as Chiten: record the activation so reflects can be tied to it
                            if(casterIsSelf) any = true;
                            break;
                        case ActionEffectType.StatusNoEffect:
                        case ActionEffectType.FullResistStatus:
                            e.StatusesResisted++; any = true; break;
                    }
                    if(reflected && e != entry && (e.Damage | e.Heal | e.MpGain | e.MpDrain) != 0) {
                        if(e.Kind == CombatEntryKind.Reflect) {
                            TrackShield(e, caster, header->GlobalSequence);
                        }
                        Add(e);
                    }
                }
                if(selfProc != null && selfProc.Heal > 0) {
                    Add(selfProc);
                }
                if(any) {
                    if(hadDamage && entry.Direction != CombatDirection.Self) {
                        TrackShield(entry, targetIsSelf ? _plugin.ObjectTable.LocalPlayer : target, header->GlobalSequence);
                    }
                    Add(entry);
                }
            }
        } catch(Exception ex) {
            Plugin.Log2.Error(ex, "FL combat log: action effect");
        } finally {
            if(t0 != 0) _hookTicks += Stopwatch.GetTimestamp() - t0;
            _actionEffectHook!.Original(casterEntityId, casterPtr, targetPos, header, effects, targetIds);
        }
    }

    /// <summary>A Self entry for a heal your statuses produced when <paramref name="attackerHit"/> landed on you.</summary>
    private CombatLogEntry SelfProcEntry(CombatLogEntry attackerHit, uint seq) {
        var via = ActiveProcStatuses();
        return new CombatLogEntry {
            Timestamp = attackerHit.Timestamp,
            Direction = CombatDirection.Self,
            Kind = CombatEntryKind.Action,
            ActionName = (via ?? "Heal") + " (when hit)",
            Via = via,
            Lifesteal = true,
            GlobalSequence = seq,
            // who hit you and set it off
            Other = attackerHit.Other,
            OtherIsPlayer = attackerHit.OtherIsPlayer,
            OtherClassJobId = attackerHit.OtherClassJobId,
        };
    }

    private static readonly string[] ReflectStatusNames = ["Chiten"];

    /// <summary>
    /// A Dealt entry for damage your status reflected onto <paramref name="attackerHit"/>'s attacker.
    /// Named after your active reflect status (e.g. Chiten), or "Reflected damage" if none is recognised.
    /// </summary>
    private CombatLogEntry ReflectEntry(CombatLogEntry attackerHit, uint seq) {
        string name = "Reflected damage";
        uint id = 0, icon = 0;
        var me = _plugin.ObjectTable.LocalPlayer;
        if(me != null) {
            foreach(var st in me.StatusList) {
                if(st.StatusId == 0) continue;
                var info = StatusInfo(st.StatusId);
                if(Array.IndexOf(ReflectStatusNames, info.Name) >= 0) {
                    name = info.Name; id = st.StatusId; icon = info.Icon;
                    break;
                }
            }
        }
        return new CombatLogEntry {
            Timestamp = attackerHit.Timestamp,
            Direction = CombatDirection.Dealt,
            Kind = CombatEntryKind.Reflect,
            ActionId = id,
            ActionName = name,
            Icon = icon,
            GlobalSequence = seq,
            Other = attackerHit.Other,
            OtherIsPlayer = attackerHit.OtherIsPlayer,
            OtherClassJobId = attackerHit.OtherClassJobId,
            OtherHpBefore = attackerHit.OtherHpBefore,
            OtherMaxHp = attackerHit.OtherMaxHp,
        };
    }

    private static CombatLogEntry Clone(CombatLogEntry src, CombatDirection dir) => new() {
        Timestamp = src.Timestamp, Kind = src.Kind, ActionId = src.ActionId, ActionName = src.ActionName, Icon = src.Icon,
        FromPet = src.FromPet, GlobalSequence = src.GlobalSequence, Direction = dir, Other = "(self)",
    };

    /// <summary>
    /// If the victim had a shield, note it. A hit that also did HP damage broke the shield completely, so the
    /// whole shield counts as absorbed right away; the effect result (if it arrives) refines it either way.
    /// </summary>
    private void TrackShield(CombatLogEntry entry, IGameObject? victim, uint seq) {
        if(victim is not ICharacter vc) return;
        var pct = vc.ShieldPercentage;
        if(pct == 0) return;
        entry.ShieldBefore = pct;
        if(entry.Damage > 0) {
            entry.ShieldAbsorbed = (long)pct * vc.MaxHp / 100;
        }
        if(_pendingShield.Count > 128) {
            var stale = DateTime.UtcNow.AddSeconds(-3);
            foreach(var k in _pendingShield.Where(kv => kv.Value.Timestamp < stale).Select(kv => kv.Key).ToList()) {
                _pendingShield.Remove(k);
            }
        }
        _pendingShield[(vc.EntityId, seq)] = entry;
    }

    private void EffectResultDetour(uint targetId, IntPtr data, byte isReplay) {
        long t0 = 0;
        try {
            if(_npcHpSink != null && data != IntPtr.Zero && _npcInfo.TryGetValue(targetId, out var npc) && npc != null) {
                var r = (EffectResultHeader*)data;
                if(r->MaxHp > 0) SampleNpcHp(targetId, (byte)Math.Min(100, (long)r->CurrentHp * 100 / r->MaxHp));
            }
            // fast path: nothing to match unless one of your hits landed on a shield
            if(_sink == null || _pendingShield.Count == 0 || data == IntPtr.Zero) return;
            t0 = Stopwatch.GetTimestamp();
            _hookCalls++;
            var msg = (EffectResultHeader*)data;
            if(!_pendingShield.Remove((targetId, msg->RelatedActionSequence), out var entry)) {
                // fallback: the most recent pending hit on this target within 1.5 s
                (uint, uint)? best = null;
                DateTime bestT = DateTime.UtcNow.AddSeconds(-1.5);
                foreach(var kv in _pendingShield) {
                    if(kv.Key.Target == targetId && kv.Value.Timestamp >= bestT) {
                        best = kv.Key;
                        bestT = kv.Value.Timestamp;
                    }
                }
                if(best == null || !_pendingShield.Remove(best.Value, out entry)) return;
            }
            long maxHp = msg->MaxHp;
            if(maxHp <= 0 || entry.ShieldBefore is not byte before) return;
            int after = msg->DamageShield;
            long absorbed = Math.Max(0, before - after) * maxHp / 100;
            lock(_lock) {
                entry.ShieldAbsorbed = Math.Max(entry.ShieldAbsorbed ?? 0, absorbed);
            }
        } catch(Exception ex) {
            Plugin.Log2.Error(ex, "FL combat log: effect result");
        } finally {
            if(t0 != 0) _hookTicks += Stopwatch.GetTimestamp() - t0;
            _effectResultHook.Original(targetId, data, isReplay);
        }
    }

    private void HoTDoTDetour(IntPtr targetStatusManager, IntPtr targetObj, uint statusId, uint kind, int amount, uint sourceEntityId, int beneficial) {
        long t0 = 0;
        try {
            // kind: 3 = damage, 4 = heal, 11 = mp
            if(_sink == null) return;
            t0 = Stopwatch.GetTimestamp();
            _hookCalls++;
            if(kind != 3 && kind != 4) return;
            // ── fast path ──
            var local = ResolveLocalId();
            if(local == 0) return;
            bool targetIsSelf = targetObj != IntPtr.Zero && ((CSGameObject*)targetObj)->EntityId == local;
            // Some ticks (e.g. Scholar's Biolysis in PvP) arrive without a status id and/or source. Work out whose
            // effect it was from the target's own status list, but only when that could involve you.
            bool combined = false;
            if(statusId == 0 || sourceEntityId is 0 or 0xE0000000) {
                if(!ResolveAnonymousTick(targetStatusManager, ref statusId, ref sourceEntityId, kind == 3, local, targetIsSelf, out combined)) return;
                _anonTicks++;
            }
            bool fromPet = sourceEntityId != local && _petIds.Contains(sourceEntityId);
            bool sourceIsSelf = sourceEntityId == local || fromPet;
            if(!sourceIsSelf && !targetIsSelf) return;
            // ── slow path ──
            var target = _plugin.ObjectTable.CreateObjectReference(targetObj);
            var source = sourceIsSelf && !fromPet ? _plugin.ObjectTable.LocalPlayer : _plugin.ObjectTable.SearchByEntityId(sourceEntityId);

            (string Name, uint Icon) info = statusId != 0 ? StatusInfo(statusId) : (kind == 3 ? "Damage over time (several)" : "Healing over time (several)", 0u);
            if(combined) info.Name += " (combined tick)";
            var entry = new CombatLogEntry {
                Timestamp = DateTime.UtcNow,
                Kind = kind == 3 ? CombatEntryKind.DoT : CombatEntryKind.HoT,
                ActionId = statusId,
                ActionName = info.Name,
                Icon = info.Icon,
                FromPet = fromPet,
                Direction = sourceIsSelf && targetIsSelf ? CombatDirection.Self
                    : sourceIsSelf ? CombatDirection.Dealt : CombatDirection.Taken,
            };
            FillOther(entry, sourceIsSelf ? target : ResolveOwner(source));
            if(kind == 3) entry.Damage = amount; else entry.Heal = amount;
            if(statusId != 0) _tickingStatuses.Add(statusId);
            Add(entry);
        } catch(Exception ex) {
            Plugin.Log2.Error(ex, "FL combat log: hot/dot");
        } finally {
            if(t0 != 0) _hookTicks += Stopwatch.GetTimestamp() - t0;
            _hotDotHook.Original(targetStatusManager, targetObj, statusId, kind, amount, sourceEntityId, beneficial);
        }
    }

    private void ActorControlDetour(uint entityId, uint type, uint p1, uint p2, uint p3, uint p4, uint p5, uint p6, uint p7, uint p8, ulong targetEntityId, byte flag) {
        long t0 = 0;
        try {
            if(_sink == null) return;
            t0 = Stopwatch.GetTimestamp();
            _hookCalls++;
            if(type != (uint)ActorControlCategory.Death) return;
            // entityId = victim, p2 = killer
            var local = ResolveLocalId();
            if(local == 0) return;
            if(entityId != local && p2 != local && !_petIds.Contains(p2)) return;
            var victim = _plugin.ObjectTable.SearchByEntityId(entityId);
            var killer = _plugin.ObjectTable.SearchByEntityId(p2);
            bool victimIsSelf = entityId == local;
            bool killerIsSelf = IsSelf(killer, out var fromPet);
            if(!victimIsSelf && !killerIsSelf) return;
            if(victimIsSelf && killerIsSelf) return;

            var entry = new CombatLogEntry {
                Timestamp = DateTime.UtcNow,
                Kind = CombatEntryKind.Death,
                FromPet = fromPet,
                Direction = killerIsSelf ? CombatDirection.Dealt : CombatDirection.Taken,
                ActionName = killerIsSelf ? "Kill" : "Death",
            };
            FillOther(entry, killerIsSelf ? victim : ResolveOwner(killer));

            lock(_lock) {
                if(_sink == null) return;
                // flag the last matching hit within 5s as the killing blow
                for(int i = _sink.Count - 1; i >= 0; i--) {
                    var e = _sink[i];
                    if((entry.Timestamp - e.Timestamp).TotalSeconds > 5) break;
                    if(e.Direction == entry.Direction && e.Kind != CombatEntryKind.Death && e.Damage > 0 && e.Other == entry.Other) {
                        e.KillingBlow = true;
                        entry.ActionId = e.ActionId;
                        entry.ActionName = e.ActionName;
                        entry.Icon = e.Icon;
                        break;
                    }
                }
                SetPosition(entry);
                _sink.Add(entry);
                _recorded++;
            }
        } catch(Exception ex) {
            Plugin.Log2.Error(ex, "FL combat log: actor control");
        } finally {
            if(t0 != 0) _hookTicks += Stopwatch.GetTimestamp() - t0;
            _actorControlHook.Original(entityId, type, p1, p2, p3, p4, p5, p6, p7, p8, targetEntityId, flag);
        }
    }
}
