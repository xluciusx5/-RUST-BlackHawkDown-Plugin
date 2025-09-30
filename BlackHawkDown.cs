using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Core.Configuration;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("BlackHawkDown", "Foxx", "1.0.1")]
    [Description("Crash-site PvP event with capture-and-hold, zones, and rewards; no external deps.")]
    public class BlackHawkDown : RustPlugin
    {
        // =========================
        // ISO
        // =========================
        // Document Owner: Foxx
        // Change Log:
        // v1.0.1 (2025-09-30): Initial MVP release (inner/outer zones, capture/hold, RP, crate rewards).
        // Review: TBD

        #region Config

        private ConfigData _config;

        public class ConfigData
        {
            public GeneralSettings General = new GeneralSettings();
            public ZoneSettings Zones = new ZoneSettings();
            public CaptureSettings Capture = new CaptureSettings();
            public RewardSettings Rewards = new RewardSettings();
            public RestrictionSettings Restrictions = new RestrictionSettings();
            public VisualSettings Visuals = new VisualSettings();
            public RPSettings RP = new RPSettings();
        }

        public class GeneralSettings
        {
            public string AdminPermission = "bhd.admin";
            public float EventDurationSeconds = 1800f; // Y minutes total, e.g. 30m
            public bool AutoDespawnOnEnd = true;
            public bool ShowHudTimer = true;
            public bool AnnounceToServer = true;
            public float CooldownMinutes = 120f; // between events if you schedule later
        }

        public class ZoneSettings
        {
            public float InnerRadius = 20f; // capture ring
            public float OuterRadius = 55f; // skirmish ring
            public bool BlockTurrets = true;
            public bool BlockSAM = true;
            public bool BlockTC = true;
            public bool BlockBedsBags = true;
            public bool AllowBarricadesOuterRing = true;
        }

        public class CaptureSettings
        {
            public float ClaimSeconds = 30f;      // time uncontested to become Rangers
            public float HoldToWinSeconds = 720f; // X minutes total, e.g. 12m = 720s
            public float ContestPauseGrace = 0.5f; // frame jitter smoothing
        }

        public class RewardSettings
        {
            public int RPPerInterval = 50;
            public float RPIntervalSeconds = 60f;
            public int RPBonusOnExtraction = 300;
            public int RPBonusHostilesOnFail = 150;
            public int MaxCrateCount = 1; // how many locked crates to spawn
            public float CrateUnlockWindowSeconds = 180f; // time to open after win
            public List<string> CrateLootItemShortnames = new List<string>
            {
                "rifle.ak", "ammo.rifle", "explosive.timed", "ammo.rocket.basic", "metal.refined"
            };
            public int CrateLootStacks = 6; // how many stacks to add
            public int CrateLootStackAmount = 1; // amount per stack (varies per item)
        }

        public class RestrictionSettings
        {
            // Items explicitly blocked within zones (shortnames)
            public List<string> BlockedShortnames = new List<string>
            {
                "toolcupboard", "sleepingbag", "bed", "autoturret",
                "sam_site", "sam_site_static"
            };
            // Allowed deploys in outer ring (shortnames)
            public List<string> AllowedOuterRingShortnames = new List<string>
            {
                "barricade.concrete", "barricade.sandbags", "barricade.stone"
            };
        }

        public class VisualSettings
        {
            public string MarkerColor = "1,0,0,1"; // RGBA
            public string MarkerOutline = "1,1,1,1";
            public float MarkerRadius = 0.35f;     // map marker size
            public string CrashPrefab = "";        // leave blank to use default fallback set below
            public int SmokeEffectCount = 2;
            public int FireBarrelCount = 2;
        }

        public class RPSettings
        {
            public string CurrencyName = "RP";
            public bool SaveToData = true;
        }

        protected override void LoadDefaultConfig()
        {
            _config = new ConfigData();
            SaveConfig();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<ConfigData>();
                if (_config == null) throw new Exception("Config empty, loading defaults");
            }
            catch
            {
                PrintWarning("Invalid config, generating new.");
                LoadDefaultConfig();
            }
        }

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        #endregion

        #region Data (RP bank & stats)

        private DynamicConfigFile _dataFile;
        private PersistentData _data = new PersistentData();

        public class PersistentData
        {
            public Dictionary<ulong, PlayerData> Players = new Dictionary<ulong, PlayerData>();
            public string LastWinnerTeam = "";
        }

        public class PlayerData
        {
            public int RP = 0;
            public int KillsNearEvent = 0;
            public int HoldsThisWipe = 0;
        }

        private void LoadData()
        {
            _dataFile = Interface.Oxide.DataFileSystem.GetFile(Name);
            try
            {
                _data = _dataFile.ReadObject<PersistentData>();
                if (_data == null) _data = new PersistentData();
            }
            catch
            {
                _data = new PersistentData();
            }
        }

        private void SaveData()
        {
            if (!_config.RP.SaveToData) return;
            _dataFile.WriteObject(_data);
        }

        #endregion

        #region State

        private enum EventState { Idle, Announced, Active, Extraction, Ended }
        private EventState _state = EventState.Idle;

        private Vector3 _crashPos = Vector3.zero;
        private MapMarkerGenericRadius _marker;

        private Zone _innerZone, _outerZone;

        private float _startTime;
        private float _holdAccumulated; // seconds
        private float _lastRPIntervalTick;

        private ulong _rangerTeamId = 0; // team's leader userID or computed team hash
        private HashSet<ulong> _rangerMembers = new HashSet<ulong>(); // loose membership
        private HashSet<ulong> _playersInInner = new HashSet<ulong>();
        private HashSet<ulong> _playersInOuter = new HashSet<ulong>();

        private bool _crateUnlocked = false;
        private float _extractionEndTime;

        private List<BaseEntity> _spawnedProps = new List<BaseEntity>();
        private List<LockedByEntCrate> _spawnedCrates = new List<LockedByEntCrate>();

        #endregion

        #region Oxide Hooks

        private void Init()
        {
            permission.RegisterPermission(_config.General.AdminPermission, this);
            LoadData();
        }

        private void OnServerInitialized()
        {
            // no-op
        }

        private void Unload()
        {
            CleanupEvent();
            SaveData();
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            _playersInInner.Remove(player.userID);
            _playersInOuter.Remove(player.userID);
        }

        // Block forbidden deployables in zones
        private object CanBuild(Planner planner, Construction prefab, Construction.Target target)
        {
            if (_state != EventState.Active && _state != EventState.Extraction) return null;
            var player = planner?.GetOwnerPlayer();
            if (player == null) return null;

            var shortname = prefab?.info?.shortname ?? "";
            if (string.IsNullOrEmpty(shortname)) return null;

            // quick zone check
            var pos = target.position;
            bool inInner = _innerZone != null && _innerZone.Contains(pos);
            bool inOuter = _outerZone != null && _outerZone.Contains(pos);

            if (!inInner && !inOuter) return null;

            // Hard-blocked?
            if (_config.Restrictions.BlockedShortnames.Contains(shortname))
                return false;

            // Inner ring: block turrets/TC/SAM/beds/bags ALWAYS
            if (inInner)
            {
                if (_config.Zones.BlockTurrets && shortname.Contains("autoturret")) return false;
                if (_config.Zones.BlockSAM && shortname.Contains("sam_site")) return false;
                if (_config.Zones.BlockTC && shortname == "toolcupboard") return false;
                if (_config.Zones.BlockBedsBags && (shortname == "sleepingbag" || shortname == "bed")) return false;

                // limit build spam in inner completely
                return false;
            }

            // Outer ring rules
            if (inOuter)
            {
                if (_config.Zones.BlockTC && shortname == "toolcupboard") return false;
                if (_config.Zones.BlockBedsBags && (shortname == "sleepingbag" || shortname == "bed")) return false;

                if (!_config.Zones.AllowBarricadesOuterRing)
                    return false;

                // If allowed list exists, enforce it (optional strictness)
                if (_config.Restrictions.AllowedOuterRingShortnames?.Count > 0)
                {
                    if (!_config.Restrictions.AllowedOuterRingShortnames.Contains(shortname))
                        return false;
                }
            }

            return null;
        }

        // Track kills near event for optional Hostiles bonus
        private void OnEntityDeath(BaseCombatEntity entity, HitInfo info)
        {
            if (_state != EventState.Active && _state != EventState.Extraction) return;
            if (entity == null || info == null) return;
            if (!(entity is BasePlayer victim)) return;

            var attacker = info.InitiatorPlayer;
            if (attacker == null || attacker == victim) return;

            if (!_outerZone?.Contains(attacker.transform.position) ?? true) return;

            var pd = GetPlayerData(attacker.userID);
            pd.KillsNearEvent++;
        }

        // Zone presence tracking using invisible triggers
        private void OnPlayerTick(BasePlayer player)
        {
            if (_state != EventState.Active && _state != EventState.Extraction) return;
            if (!player || !player.IsConnected) return;

            var pos = player.transform.position;
            bool inner = _innerZone != null && _innerZone.Contains(pos);
            bool outer = _outerZone != null && _outerZone.Contains(pos);

            ToggleInSet(_playersInInner, player.userID, inner);
            ToggleInSet(_playersInOuter, player.userID, outer);
        }

        private void FixedUpdate()
        {
            if (_state != EventState.Active) return;

            // Contest logic
            bool contested = IsContested();
            if (!contested && IsRangerInInner())
            {
                _holdAccumulated += Time.fixedDeltaTime;
                // RP interval ticks for defenders
                if (Time.realtimeSinceStartup - _lastRPIntervalTick >= _config.Rewards.RPIntervalSeconds)
                {
                    _lastRPIntervalTick = Time.realtimeSinceStartup;
                    AwardRPToRangers(_config.Rewards.RPPerInterval);
                }
            }

            // Time checks
            var elapsed = Time.realtimeSinceStartup - _startTime;
            if (!_crateUnlocked && _holdAccumulated >= _config.Capture.HoldToWinSeconds)
                BeginExtractionPhase();
            else if (elapsed >= _config.General.EventDurationSeconds)
                EndEventHostilesWin();
        }

        #endregion

        #region Commands

        [ChatCommand("bhd")]
        private void CmdBhd(BasePlayer player, string cmd, string[] args)
        {
            if (player != null && !permission.UserHasPermission(player.UserIDString, _config.General.AdminPermission))
            {
                SendReply(player, "No permission.");
                return;
            }

            if (args.Length == 0)
            {
                SendReply(player, "Usage: /bhd start | stop | status | test");
                return;
            }

            var sub = args[0].ToLower();
            switch (sub)
            {
                case "start":
                    if (_state == EventState.Active || _state == EventState.Extraction)
                    {
                        SendReply(player, "Event already running.");
                        return;
                    }
                    Vector3 pos = player != null ? player.transform.position + player.eyes.heading * 10f : GetRandomFlatPos();
                    StartEvent(pos);
                    SendReply(player, $"BHD started at {ToGrid(pos)}");
                    break;

                case "stop":
                    CleanupEvent();
                    _state = EventState.Ended;
                    Broadcast("BHD event ended by admin.");
                    break;

                case "status":
                    SendReply(player, $"State={_state}, Hold={_holdAccumulated:F1}s, Rangers={( _rangerTeamId==0 ? "None" : _rangerTeamId.ToString())}, CrateUnlocked={_crateUnlocked}");
                    break;

                case "test":
                    // quick spawn+zones only
                    var tpos = player != null ? player.transform.position + Vector3.forward * 5f : GetRandomFlatPos();
                    SpawnCrashSite(tpos);
                    SetupZones(tpos);
                    SendReply(player, "Spawned test site + zones. Use /bhd stop to cleanup.");
                    break;

                default:
                    SendReply(player, "Usage: /bhd start | stop | status | test");
                    break;
            }
        }

        #endregion

        #region Event Core

        private void StartEvent(Vector3 pos)
        {
            _crashPos = pos;
            _holdAccumulated = 0f;
            _rangerTeamId = 0;
            _rangerMembers.Clear();
            _crateUnlocked = false;
            _playersInInner.Clear();
            _playersInOuter.Clear();

            SpawnCrashSite(pos);
            SetupZones(pos);
            CreateMarker(pos);

            _startTime = Time.realtimeSinceStartup;
            _lastRPIntervalTick = Time.realtimeSinceStartup;
            _state = EventState.Active;

            if (_config.General.AnnounceToServer)
                Broadcast($"🚁 Black Hawk Down at <color=#ff5555>{ToGrid(pos)}</color>! Secure the crash site!");
        }

        private void BeginExtractionPhase()
        {
            _crateUnlocked = true;
            _state = EventState.Extraction;
            _extractionEndTime = Time.realtimeSinceStartup + _config.Rewards.CrateUnlockWindowSeconds;

            UnlockCrates();
            AwardRPToRangers(_config.Rewards.RPBonusOnExtraction);

            Broadcast("🟢 Extraction window open! Crash crate unlocked for the Rangers.");

            // End after window
            timer.Once(_config.Rewards.CrateUnlockWindowSeconds, () =>
            {
                if (_state == EventState.Extraction)
                {
                    Broadcast("✅ Rangers extracted successfully.");
                    EndEvent(true);
                }
            });
        }

        private void EndEventHostilesWin()
        {
            // Hostiles win on timeout
            AwardRPToTopHostiles(_config.Rewards.RPBonusHostilesOnFail);
            Broadcast("❌ Rangers failed to extract. Hostiles control the crash site.");
            EndEvent(false);
        }

        private void EndEvent(bool rangersWon)
        {
            _state = EventState.Ended;
            _data.LastWinnerTeam = rangersWon ? "Rangers" : "Hostiles";
            SaveData();
            if (_config.General.AutoDespawnOnEnd)
                CleanupEvent();
        }

        private void CleanupEvent()
        {
            RemoveMarker();

            if (_innerZone != null) _innerZone.Destroy();
            if (_outerZone != null) _outerZone.Destroy();
            _innerZone = _outerZone = null;

            foreach (var e in _spawnedProps.Where(x => x && !x.IsDestroyed))
                e.Kill();
            _spawnedProps.Clear();

            foreach (var c in _spawnedCrates.Where(x => x && !x.IsDestroyed))
                c.Kill();
            _spawnedCrates.Clear();

            _playersInInner.Clear();
            _playersInOuter.Clear();
            _rangerMembers.Clear();
            _rangerTeamId = 0;
        }

        #endregion

        #region Crash Site / Visuals

        private void SpawnCrashSite(Vector3 pos)
        {
            // 1) Locked crate(s)
            for (int i = 0; i < Mathf.Max(1, _config.Rewards.MaxCrateCount); i++)
            {
                var crate = GameManager.server.CreateEntity("assets/prefabs/deployable/lockable/lockedbytcode/lockedbytechcrate.prefab", pos + UnityEngine.Random.insideUnitSphere * 3f);
                if (crate != null)
                {
                    crate.Spawn();
                    var lb = crate.GetComponent<LockedByEntCrate>();
                    if (lb != null) _spawnedCrates.Add(lb);
                    _spawnedProps.Add(crate);
                }
            }

            // 2) Fire barrels / smoke effects
            for (int i = 0; i < _config.Visuals.FireBarrelCount; i++)
            {
                var fire = GameManager.server.CreateEntity("assets/bundled/prefabs/oilfireballsmall.prefab", pos + UnityEngine.Random.insideUnitSphere * 4f);
                if (fire != null) { fire.Spawn(); _spawnedProps.Add(fire); }
            }
            for (int i = 0; i < _config.Visuals.SmokeEffectCount; i++)
            {
                var smoke = GameManager.server.CreateEntity("assets/bundled/prefabs/fx/smoke_signal_full.prefab", pos + UnityEngine.Random.insideUnitSphere * 5f);
                if (smoke != null) { smoke.Spawn(); _spawnedProps.Add(smoke); }
            }

            // 3) Optional: Heli wreck visual if you have a prefab path
            if (!string.IsNullOrEmpty(_config.Visuals.CrashPrefab))
            {
                var wreck = GameManager.server.CreateEntity(_config.Visuals.CrashPrefab, pos);
                if (wreck != null) { wreck.Spawn(); _spawnedProps.Add(wreck); }
            }
        }

        private void UnlockCrates()
        {
            foreach (var lb in _spawnedCrates)
            {
                if (!lb || lb.IsDestroyed) continue;
                var loot = lb.GetComponent<LootContainer>();
                if (loot != null)
                {
                    loot.inventory?.Clear();
                    // simple loot generator
                    foreach (var shortname in _config.Rewards.CrateLootItemShortnames.Take(_config.Rewards.CrateLootStacks))
                    {
                        var def = ItemManager.FindItemDefinition(shortname);
                        if (def == null) continue;
                        int amount = Mathf.Max(1, _config.Rewards.CrateLootStackAmount);
                        var it = ItemManager.Create(def, amount);
                        it?.MoveToContainer(loot.inventory);
                    }
                }
                lb.SetFlag(BaseEntity.Flags.Locked, false); // unlock
                lb.SendNetworkUpdateImmediate();
            }
        }

        private void CreateMarker(Vector3 pos)
        {
            RemoveMarker();
            _marker = GameManager.server.CreateEntity("assets/prefabs/tools/map/genericradiusmarker.prefab", pos) as MapMarkerGenericRadius;
            if (_marker != null)
            {
                _marker.alpha = 1f;
                _marker.color1 = ParseColor(_config.Visuals.MarkerColor);
                _marker.color2 = ParseColor(_config.Visuals.MarkerOutline);
                _marker.radius = _config.Visuals.MarkerRadius;
                _marker.Spawn();
            }
        }

        private void RemoveMarker()
        {
            if (_marker != null)
            {
                _marker.Kill();
                _marker = null;
            }
        }

        #endregion

        #region Zones

        private void SetupZones(Vector3 pos)
        {
            _innerZone = new Zone(this, pos, _config.Zones.InnerRadius);
            _outerZone = new Zone(this, pos, _config.Zones.OuterRadius);
        }

        private class Zone
        {
            private readonly BlackHawkDown _plugin;
            private readonly GameObject _go;
            private readonly SphereCollider _col;

            public Vector3 Center { get; private set; }
            public float Radius { get; private set; }

            public Zone(BlackHawkDown plugin, Vector3 center, float radius)
            {
                _plugin = plugin;
                Center = center;
                Radius = radius;

                _go = new GameObject("BHDZone");
                _go.transform.position = center;
                _col = _go.AddComponent<SphereCollider>();
                _col.isTrigger = true;
                _col.radius = radius;
            }

            public bool Contains(Vector3 pos)
            {
                return (pos - Center).sqrMagnitude <= Radius * Radius;
            }

            public void Destroy()
            {
                if (_go != null) UnityEngine.Object.Destroy(_go);
            }
        }

        #endregion

        #region Capture / Teams / RP

        private bool IsContested()
        {
            // Players inside inner ring
            var inInner = _playersInInner.ToList();

            // No one inside = neutral (contested)
            if (inInner.Count == 0) return true;

            // First capture step: if no Rangers yet, we need 30s uncontested by a candidate team
            if (_rangerTeamId == 0)
            {
                // try to claim
                TryClaimRangers(inInner);
                // consider contested until claimed
                return true;
            }

            // After claimed: contested if any hostile (non-ranger) is inside inner
            foreach (var uid in inInner)
            {
                if (!_rangerMembers.Contains(uid))
                    return true;
            }
            return false;
        }

        private bool IsRangerInInner()
        {
            if (_rangerTeamId == 0) return false;
            foreach (var uid in _playersInInner)
                if (_rangerMembers.Contains(uid)) return true;
            return false;
        }

        private void TryClaimRangers(List<ulong> candidates)
        {
            // Simple heuristic: use first candidate's "team id" derived from Rust team or solo UID.
            var leader = BasePlayer.FindByID(candidates[0]);
            if (leader == null) return;

            ulong teamId = leader.currentTeam != 0 ? leader.currentTeam : leader.userID;

            // Start a 30s claim if not already claiming
            timer.Once(_config.Capture.ClaimSeconds, () =>
            {
                // Still no rangers? Check if inner is homogenous to this team
                var now = _playersInInner.ToList();
                if (now.Count == 0) return;

                // Build membership snapshot
                var members = new HashSet<ulong>();
                foreach (var uid in now)
                {
                    var p = BasePlayer.FindByID(uid);
                    if (p == null) continue;
                    ulong tid = p.currentTeam != 0 ? p.currentTeam : p.userID;
                    if (tid == teamId) members.Add(uid);
                    else
                    {
                        // contested by another team; abort
                        return;
                    }
                }

                // Claim!
                _rangerTeamId = teamId;
                _rangerMembers = members;
                _holdAccumulated = 0f;
                _lastRPIntervalTick = Time.realtimeSinceStartup;
                Broadcast("🪖 Rangers have secured the crash site. Hold to extract!");
            });
        }

        private void AwardRPToRangers(int amount)
        {
            foreach (var uid in _rangerMembers)
            {
                var pd = GetPlayerData(uid);
                pd.RP += amount;
            }
            SaveData();
        }

        private void AwardRPToTopHostiles(int amount)
        {
            // Find top killers near zone excluding rangers
            var top = _data.Players
                .Where(kv => !_rangerMembers.Contains(kv.Key))
                .OrderByDescending(kv => kv.Value.KillsNearEvent)
                .Take(3)
                .ToList();

            foreach (var kv in top)
                kv.Value.RP += amount;

            SaveData();
        }

        private PlayerData GetPlayerData(ulong uid)
        {
            if (!_data.Players.TryGetValue(uid, out var pd))
            {
                pd = new PlayerData();
                _data.Players[uid] = pd;
            }
            return pd;
        }

        #endregion

        #region Utils

        private void Broadcast(string msg)
        {
            if (!_config.General.AnnounceToServer) return;
            Server.Broadcast($"<color=#ffcc66>[BHD]</color> {msg}");
        }

        private Vector3 GetRandomFlatPos()
        {
            // crude fallback: center of map + random offset
            float size = TerrainMeta.Size.x * 0.35f;
            for (int i = 0; i < 30; i++)
            {
                var pos = new Vector3(UnityEngine.Random.Range(-size, size), 1000f, UnityEngine.Random.Range(-size, size));
                pos.y = TerrainMeta.HeightMap.GetHeight(pos);
                if (pos.y > WaterSystem.GetHeight(pos) + 3f) return pos;
            }
            return Vector3.zero;
        }

        private string ToGrid(Vector3 pos)
        {
            return GridReference(pos);
        }

        private Color ParseColor(string rgba)
        {
            try
            {
                var s = rgba.Split(',');
                return new Color(
                    float.Parse(s[0]), float.Parse(s[1]),
                    float.Parse(s[2]), float.Parse(s[3]));
            }
            catch { return Color.red; }
        }

        // borrowed helper from Rust+friendly utilities (simplified)
        private static string GridReference(Vector3 pos)
        {
            var size = TerrainMeta.Size.x;
            var half = size / 2f;
            float x = Mathf.Clamp(pos.x + half, 0, size);
            float z = Mathf.Clamp((size - (pos.z + half)), 0, size);
            int cellX = Mathf.Clamp(Mathf.FloorToInt(x / 146.3f), 0, 25); // approx cells
            int cellZ = Mathf.Clamp(Mathf.FloorToInt(z / 146.3f), 0, 25);
            char letter = (char)('A' + cellX);
            return $"{letter}-{cellZ}";
        }

        private void ToggleInSet(HashSet<ulong> set, ulong id, bool shouldBeIn)
        {
            if (shouldBeIn) set.Add(id);
            else set.Remove(id);
        }

        #endregion
    }
}
