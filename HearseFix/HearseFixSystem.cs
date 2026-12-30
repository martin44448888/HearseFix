using System.Collections.Generic;
using System.Text;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
using Game.Pathfind;
using DeathcareFacility = Game.Buildings.DeathcareFacility;
using Hospital = Game.Buildings.Hospital;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace HearseFix
{
    /// <summary>
    /// Finds dead cims a hearse will never collect, and removes them the way a cemetery or
    /// crematorium does when it processes a body (it adds Deleted to the citizen; the game cleans up
    /// the rest, icon included). Scan only lists them.
    ///
    /// Stuck, and removed by the fix:
    /// - Bodies in a building whose hearse search keeps failing while a deathcare building that may
    ///   serve it (district limits included) is able to send a hearse: at least kNewFails failures counted only while hearses
    ///   were available (failures from a time without a working cemetery don't count, so building the
    ///   first cemetery late never removes the bodies it's about to collect), and MinFails in total.
    ///   Counting starts over whenever a hearse is seen assigned to the body: a hearse that was sent
    ///   and then lost in traffic is a traffic problem, not an unreachable body.
    /// - "Ghost" bodies with no location at all (not in a building, a vehicle or on foot) and at
    ///   least MinFails failures: no hearse can ever find them.
    /// Left alone: bodies in a city without a working cemetery (none, full, or no free hearses):
    /// those are the player's to fix. Bodies in a vehicle, a hospital or a deathcare building are
    /// on their way, and never touched.
    ///
    /// How the game handles a dead cim (HealthProblemSystem / HealthcareDispatchSystem):
    /// - Dead + RequireTransport: the cim asks for a hearse with a HealthcareRequest. The request is
    ///   only created if the building it lies in has an inside room (BuildingFlags.HasInsideRoom).
    /// - The dispatch looks for a path from a deathcare facility with free hearses and room for bodies
    ///   to the corpse. A failed search counts up ServiceRequest.m_FailCount and is retried.
    /// - HealthProblem.m_Timer counts up while waiting; at a threshold the "Waiting for a hearse" icon appears.
    /// </summary>
    public partial class HearseFixSystem : GameSystemBase
    {
        public enum HearseAction { None, Scan, Fix }

        // Short-term state: reset on every city load.
        private static HearseAction s_Pending = HearseAction.None;
        public static string LastSummary { get; private set; } = "No scan yet.";
        public static void Request(HearseAction action) => s_Pending = action;

        /// <summary>
        /// Failed hearse searches that take about this many in-game months (days on the clock) after
        /// death. A request is checked every 256 frames (16 update groups, every 16 frames) and waits
        /// 2^n - 1 checks after its n-th failure, at most 255: the first 8 failures take 247 checks in
        /// all, then each one about 255 more (about 6 in-game hours). A day is 1024 checks.
        /// 1 month = 11 failures, 2 = 15, 3 = 19, 6 = 31.
        /// </summary>
        public static int FailsForMonths(int months)
        {
            int m = System.Math.Max(1, months);
            return 8 + (int)System.Math.Round((m * 1024f - 247f) / 255f);
        }

        /// <summary>Failures before a body counts, from the "Wait before removing" option.</summary>
        public static int MinFails => FailsForMonths(Mod.Settings != null ? Mod.Settings.WaitMonths : Setting.kDefaultWaitMonths);

        /// <summary>
        /// For the automatic fix, failures that must happen while hearses that may serve the body are
        /// available (about 18 in-game hours once the game retries every 6 hours), so failures from a
        /// time without a working cemetery don't count.
        /// </summary>
        public const int kNewFails = 3;

        // Each body's failure count when it was first seen with hearses available (this session only).
        private static readonly Dictionary<Entity, int> s_Baseline = new Dictionary<Entity, int>();

        // A hearse that was sent but got lost (despawned in a traffic deadlock, deleted, removed by a
        // traffic mod) also counts as a failure (HealthcareDispatchSystem: ValidateHandler fails, then
        // ResetFailedRequest). Those are traffic problems, not unreachable bodies. So the bodies being
        // counted are checked this often, and any that has a hearse assigned starts counting over.
        // A hearse stays assigned for at least the drive, far longer than this interval.
        private const uint kWatchIntervalFrames = 512;  // ~3 in-game minutes
        private uint m_LastWatchFrame;

        private const uint kAutoIntervalFrames = 32768;   // ~3 in-game hours (262144 frames per day)
        private const uint kFirstAutoDelayFrames = 2048;  // first run ~10 in-game minutes after load

        private SimulationSystem m_SimulationSystem;
        private uint m_LastAutoFrame;

        private PrefabSystem m_PrefabSystem;
        private Game.UI.NameSystem m_NameSystem;
        private Game.Simulation.CitySystem m_CitySystem;
        private EntityQuery m_DeadQuery;
        private EntityQuery m_DeathcareQuery;

        private sealed class Place
        {
            public Entity Building;
            public int Dead, Waiting, NoRequest, Pending, Dispatched, MaxTimer, MaxFails;
            public readonly List<string> Details = new List<string>();
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_NameSystem = World.GetOrCreateSystemManaged<Game.UI.NameSystem>();
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_CitySystem = World.GetOrCreateSystemManaged<Game.Simulation.CitySystem>();
            m_DeadQuery = GetEntityQuery(
                ComponentType.ReadOnly<Citizen>(),
                ComponentType.ReadOnly<HealthProblem>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
            m_DeathcareQuery = GetEntityQuery(
                ComponentType.ReadOnly<DeathcareFacility>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            s_Pending = HearseAction.None;
            s_Baseline.Clear();
            LastSummary = Mod.VersionSupported
                ? "No scan yet."
                : $"Fix disabled: built for game {string.Join(" / ", Mod.kSupportedGameVersions)}, running {Mod.RunningGameVersion}.";
            m_LastAutoFrame = m_SimulationSystem.frameIndex - kAutoIntervalFrames + kFirstAutoDelayFrames;
            m_LastWatchFrame = m_SimulationSystem.frameIndex;
        }

        /// <summary>Starts counting over for any body being counted that has a hearse assigned now.</summary>
        private void WatchCandidates()
        {
            if (s_Baseline.Count == 0)
                return;
            List<Entity> reset = null;
            foreach (KeyValuePair<Entity, int> item in s_Baseline)
            {
                Entity cim = item.Key;
                if (!EntityManager.Exists(cim) || !EntityManager.HasComponent<HealthProblem>(cim))
                {
                    (reset ??= new List<Entity>()).Add(cim);
                    continue;
                }
                Entity req = EntityManager.GetComponentData<HealthProblem>(cim).m_HealthcareRequest;
                if (req != Entity.Null && EntityManager.Exists(req) && EntityManager.HasComponent<Dispatched>(req))
                    (reset ??= new List<Entity>()).Add(cim);
            }
            if (reset != null)
            {
                foreach (Entity cim in reset)
                    s_Baseline.Remove(cim);
            }
        }

        protected override void OnUpdate()
        {
            uint frame = m_SimulationSystem.frameIndex;
            if (frame - m_LastWatchFrame >= kWatchIntervalFrames)
            {
                m_LastWatchFrame = frame;
                WatchCandidates();
            }
            HearseAction action = s_Pending;
            s_Pending = HearseAction.None;
            if (action == HearseAction.Fix && !Mod.VersionSupported)
                action = HearseAction.Scan;

            bool auto = false;
            if (action == HearseAction.None)
            {
                if (frame - m_LastAutoFrame < kAutoIntervalFrames)
                    return;
                m_LastAutoFrame = frame;
                if (!Mod.VersionSupported || Mod.Settings == null || !Mod.Settings.AutoFix)
                    return;
                action = HearseAction.Fix;
                auto = true;
            }
            Scan(action == HearseAction.Fix, auto);
        }

        private void Scan(bool fix, bool auto)
        {
            var log = new StringBuilder();

            // City-wide: can anyone pick up bodies at all?
            // Road outside connections carry a DeathcareFacility too, but only send hearses with the
            // Import City Services policy on (HealthcarePathfindSetup checks CityOption.ImportOutsideServices).
            bool import = m_CitySystem.City != Entity.Null && EntityManager.HasComponent<Game.City.City>(m_CitySystem.City)
                && Game.City.CityUtils.CheckOption(EntityManager.GetComponentData<Game.City.City>(m_CitySystem.City), Game.City.CityOption.ImportOutsideServices);
            int facilities = 0, ready = 0, outside = 0;
            var readyFacilities = new List<Entity>();
            using (NativeArray<Entity> places = m_DeathcareQuery.ToEntityArray(Allocator.Temp))
            {
                log.AppendLine();
                log.Append("  Deathcare facilities:");
                foreach (Entity f in places)
                {
                    bool isOutside = EntityManager.HasComponent<Game.Objects.OutsideConnection>(f);
                    if (isOutside)
                        outside++;
                    else
                        facilities++;
                    DeathcareFacility d = EntityManager.GetComponentData<DeathcareFacility>(f);
                    bool canTake = (d.m_Flags & (DeathcareFacilityFlags.HasAvailableHearses | DeathcareFacilityFlags.HasRoomForBodies))
                        == (DeathcareFacilityFlags.HasAvailableHearses | DeathcareFacilityFlags.HasRoomForBodies);
                    if (canTake && (!isOutside || import))
                    {
                        ready++;
                        readyFacilities.Add(f);
                    }
                    log.AppendLine();
                    log.Append($"    {Name(f)} #{f.Index}: [{d.m_Flags}] stored {d.m_LongTermStoredCount}{(canTake ? "" : "  <- can't send a hearse now")}");
                }
                if (places.Length == 0)
                    log.Append(" none");
            }

            var byBuilding = new Dictionary<Entity, Place>();
            int dead = 0, waiting = 0, inTransit = 0, stuckInBuildings = 0, stuckNowhere = 0, removed = 0, longFailing = 0;
            // The automatic fix uses the strict rules; the button removes every long-failing body.
            bool manual = fix && !auto;
            // "Automatic: skip the extra check": the automatic run removes any body past the wait, as
            // long as a cemetery that may serve it can send a hearse right now. No cemetery, full
            // cemeteries and district limits still keep the dead where they are.
            bool autoLoose = fix && auto && Mod.Settings != null && Mod.Settings.AutoAnyReason;
            var removedLog = new StringBuilder();
            using (NativeArray<Entity> cims = m_DeadQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity cim in cims)
                {
                    HealthProblem hp = EntityManager.GetComponentData<HealthProblem>(cim);
                    if ((hp.m_Flags & HealthProblemFlags.Dead) == 0 || (hp.m_Flags & HealthProblemFlags.RequireTransport) == 0)
                        continue;
                    dead++;

                    Entity building = EntityManager.HasComponent<CurrentBuilding>(cim)
                        ? EntityManager.GetComponentData<CurrentBuilding>(cim).m_CurrentBuilding : Entity.Null;
                    Entity transport = EntityManager.HasComponent<CurrentTransport>(cim)
                        ? EntityManager.GetComponentData<CurrentTransport>(cim).m_CurrentTransport : Entity.Null;
                    if (building == Entity.Null)
                        inTransit++;

                    if (!byBuilding.TryGetValue(building, out Place place))
                        byBuilding[building] = place = new Place { Building = building };
                    place.Dead++;
                    if (hp.m_Timer > 0)
                    {
                        place.Waiting++;
                        waiting++;
                    }
                    if (hp.m_Timer > place.MaxTimer)
                        place.MaxTimer = hp.m_Timer;

                    string state;
                    Entity req = hp.m_HealthcareRequest;
                    if (req == Entity.Null || !EntityManager.Exists(req) || !EntityManager.HasComponent<HealthcareRequest>(req))
                    {
                        place.NoRequest++;
                        state = "NO hearse request";
                    }
                    else
                    {
                        ServiceRequest sr = EntityManager.HasComponent<ServiceRequest>(req) ? EntityManager.GetComponentData<ServiceRequest>(req) : default;
                        if (sr.m_FailCount > place.MaxFails)
                            place.MaxFails = sr.m_FailCount;
                        if (EntityManager.HasComponent<Dispatched>(req))
                        {
                            place.Dispatched++;
                            Entity handler = EntityManager.GetComponentData<Dispatched>(req).m_Handler;
                            string hearse = EntityManager.HasComponent<Game.Vehicles.Hearse>(handler)
                                ? $"hearse {handler.Index} [{EntityManager.GetComponentData<Game.Vehicles.Hearse>(handler).m_State}] target {(EntityManager.GetComponentData<Game.Vehicles.Hearse>(handler).m_TargetCorpse == cim ? "this cim" : "someone else")}"
                                : $"{Name(handler)} {handler.Index}{(EntityManager.Exists(handler) ? "" : " GONE")}";
                            state = $"request {req.Index} dispatched to {hearse}, fails {sr.m_FailCount}";
                        }
                        else
                        {
                            place.Pending++;
                            bool searching = EntityManager.HasComponent<PathInformation>(req);
                            state = $"request {req.Index} NOT dispatched, fails {sr.m_FailCount}, cooldown {sr.m_Cooldown}{(searching ? ", path search done/running" : "")}";
                        }
                    }
                    // Always evaluated, so the counts toward the strict rule keep building up.
                    bool served = CanBeServed(building, readyFacilities);
                    bool strict = IsStuck(cim, req, building, transport, served);
                    bool longFail = IsLongFailing(req, building, transport);
                    if (longFail)
                        longFailing++;
                    if (strict)
                    {
                        if (building == Entity.Null) stuckNowhere++; else stuckInBuildings++;
                        state = "STUCK: " + state;
                    }
                    else if (longFail)
                        state = "long failing (button only): " + state;
                    if (strict || longFail)
                    {
                        if (fix && (strict || manual || (autoLoose && served)))
                        {
                            EntityManager.AddComponent<Deleted>(cim);
                            s_Baseline.Remove(cim);
                            removed++;
                            removedLog.AppendLine();
                            removedLog.Append($"  removed cim {cim.Index} {(building == Entity.Null ? "(no location)" : "in " + Describe(building))}");
                        }
                    }
                    bool interesting = building == Entity.Null && req != Entity.Null && EntityManager.Exists(req);
                    if (place.Details.Count < 5 || (interesting && place.Details.Count < 30))
                    {
                        string purpose = EntityManager.HasComponent<TravelPurpose>(cim)
                            ? EntityManager.GetComponentData<TravelPurpose>(cim).m_Purpose.ToString() : "none";
                        string home = EntityManager.HasComponent<HouseholdMember>(cim) ? HomeOf(cim) : "";
                        place.Details.Add($"cim {cim.Index}: timer {hp.m_Timer}, purpose {purpose}{(transport != Entity.Null ? $", transport {transport.Index}{(EntityManager.HasComponent<Creature>(transport) ? " (body on foot)" : "")}{(EntityManager.Exists(transport) ? Where(transport) : " GONE")}{TargetOf(transport)}" : "")}{home}, {state}");
                    }
                }
            }

            var sorted = new List<Place>(byBuilding.Values);
            sorted.Sort((a, b) => b.Waiting != a.Waiting ? b.Waiting.CompareTo(a.Waiting) : b.Dead.CompareTo(a.Dead));
            log.AppendLine();
            log.Append($"  Buildings with dead waiting for transport: {sorted.Count}");
            foreach (Place p in sorted)
            {
                log.AppendLine();
                log.Append($"  {Describe(p.Building)}: dead {p.Dead}, icon timer>0 {p.Waiting} (max {p.MaxTimer}), no request {p.NoRequest}, not dispatched {p.Pending} (max fails {p.MaxFails}), dispatched {p.Dispatched}");
                foreach (string d in p.Details)
                {
                    log.AppendLine();
                    log.Append("      " + d);
                }
            }

            int stuck = stuckInBuildings + stuckNowhere;
            string summary = stuck == 0 && ready == 0
                ? $"{dead} dead waiting for a hearse, but no deathcare building can send one right now (none, full, or all hearses out): left alone."
                : stuck == 0
                    ? $"{dead} dead waiting for a hearse, none stuck."
                    : $"{dead} dead waiting for a hearse: {stuck} stuck ({stuckInBuildings} in buildings hearses never reach, {stuckNowhere} with no location)"
                      + (fix ? $", {removed} removed." : ".");
            if (!fix && longFailing > stuck)
                summary += $" The button would also remove {longFailing - stuck} more that have waited about {MonthsText()} for other reasons.";
            if (manual || autoLoose)
                summary = removed > 0
                    ? $"{dead} dead waiting for a hearse: removed {removed} that waited about {MonthsText()} or more."
                    : $"{dead} dead waiting for a hearse: none has waited about {MonthsText()} yet, nothing removed.";

            // Quiet automatic runs: only log when something was removed.
            if (!auto || removed > 0)
            {
                LastSummary = summary;
                if (auto)
                    Mod.log.Info($"Auto fix: {summary}{removedLog}");
                else
                {
                    string details = $"City deathcare: {facilities} buildings, {ready} able to send a hearse now (counting {outside} outside connections: Import City Services {(import ? "ON" : "off")}).";
                    Mod.log.Info($"{(fix ? "Fix" : "Scan")}: {summary} {details}{removedLog}{log}");
                }
            }
        }

        /// <summary>
        /// True when a deathcare building that can send a hearse right now is allowed to serve this
        /// building, by the game's own district rule (HealthcarePathfindSetup / AreaUtils.CheckServiceDistrict):
        /// a cemetery limited to some districts only serves buildings in those districts. A body only
        /// district-locked cemeteries could reach isn't stuck: it's the player's district setup.
        /// </summary>
        private bool CanBeServed(Entity building, List<Entity> readyFacilities)
        {
            Entity district = building != Entity.Null && EntityManager.HasComponent<Game.Areas.CurrentDistrict>(building)
                ? EntityManager.GetComponentData<Game.Areas.CurrentDistrict>(building).m_District : Entity.Null;
            foreach (Entity f in readyFacilities)
            {
                if (!EntityManager.HasBuffer<Game.Areas.ServiceDistrict>(f))
                    return true;
                DynamicBuffer<Game.Areas.ServiceDistrict> served = EntityManager.GetBuffer<Game.Areas.ServiceDistrict>(f, true);
                if (served.Length == 0)
                    return true;
                if (district == Entity.Null)
                    continue;
                for (int i = 0; i < served.Length; i++)
                {
                    if (served[i].m_District == district)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// For the "Remove stuck dead now" button only: any body whose hearse search has failed at
        /// least MinFails times and has no hearse on the way, whatever the reason (no cemetery,
        /// districts, traffic...). The player chose to clear them.
        /// </summary>
        private bool IsLongFailing(Entity request, Entity building, Entity transport)
        {
            if (request == Entity.Null || !EntityManager.Exists(request) || !EntityManager.HasComponent<HealthcareRequest>(request)
                || !EntityManager.HasComponent<ServiceRequest>(request) || EntityManager.HasComponent<Dispatched>(request))
                return false;
            if (EntityManager.GetComponentData<ServiceRequest>(request).m_FailCount < MinFails)
                return false;
            if (building != Entity.Null && (EntityManager.HasComponent<Hospital>(building) || EntityManager.HasComponent<DeathcareFacility>(building)))
                return false;
            bool nowhere = building == Entity.Null && (transport == Entity.Null || !EntityManager.Exists(transport) || EntityManager.HasComponent<Deleted>(transport));
            if (!nowhere && transport != Entity.Null && EntityManager.Exists(transport))
                return false; // in a vehicle or on foot: on its way
            return true;
        }

        /// <summary>
        /// A body the hearse search keeps failing for, that isn't on its way somewhere already.
        /// </summary>
        private bool IsStuck(Entity cim, Entity request, Entity building, Entity transport, bool hearsesAvailable)
        {
            if (request == Entity.Null || !EntityManager.Exists(request) || !EntityManager.HasComponent<HealthcareRequest>(request)
                || !EntityManager.HasComponent<ServiceRequest>(request))
            {
                s_Baseline.Remove(cim);
                return false;
            }
            if (EntityManager.HasComponent<Dispatched>(request))
            {
                s_Baseline.Remove(cim);
                return false; // a hearse is on its way
            }
            int fails = EntityManager.GetComponentData<ServiceRequest>(request).m_FailCount;
            bool nowhere = building == Entity.Null && (transport == Entity.Null || !EntityManager.Exists(transport) || EntityManager.HasComponent<Deleted>(transport));
            if (nowhere)
                return fails >= MinFails; // no location: no hearse can ever find it

            // In a building: only failures while hearses were available count.
            if (!hearsesAvailable)
            {
                s_Baseline.Remove(cim);
                return false;
            }
            if (!s_Baseline.TryGetValue(cim, out int baseline) || fails < baseline)
            {
                s_Baseline[cim] = fails;
                return false;
            }
            if (fails < MinFails || fails - baseline < kNewFails)
                return false;
            // Hospitals and deathcare buildings process their own bodies.
            if (building != Entity.Null && (EntityManager.HasComponent<Hospital>(building) || EntityManager.HasComponent<DeathcareFacility>(building)))
                return false;
            // In a vehicle or being carried: on its way.
            if (transport != Entity.Null && EntityManager.Exists(transport) && !EntityManager.HasComponent<Deleted>(transport))
                return false;
            return true;
        }

        private static string MonthsText()
        {
            int m = Mod.Settings != null ? Mod.Settings.WaitMonths : Setting.kDefaultWaitMonths;
            return m == 1 ? "1 month" : m + " months";
        }

        private string Describe(Entity building)
        {
            if (building == Entity.Null)
                return "(not in a building: on the street, in a vehicle or in transit)";
            // The address first: entity numbers change every time a city is loaded, addresses don't.
            string address = "";
            try { address = m_NameSystem.GetRenderedLabelName(building); } catch { }
            string text = string.IsNullOrEmpty(address) ? $"{Name(building)} #{building.Index}" : $"{address}: {Name(building)} #{building.Index}";
            if (EntityManager.HasComponent<Owner>(building))
                text += $" (part of {Name(EntityManager.GetComponentData<Owner>(building).m_Owner)})";
            if (EntityManager.HasComponent<PrefabRef>(building))
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
                if (EntityManager.HasComponent<BuildingData>(prefab))
                {
                    var flags = EntityManager.GetComponentData<BuildingData>(prefab).m_Flags;
                    text += (flags & Game.Prefabs.BuildingFlags.HasInsideRoom) != 0 ? " [inside room]" : " [NO inside room: the game won't ask for a hearse here]";
                }
            }
            if (EntityManager.HasComponent<Building>(building))
            {
                Building b = EntityManager.GetComponentData<Building>(building);
                text += b.m_RoadEdge == Entity.Null ? " [NO road connection]" : $" road {RoadInfo(b.m_RoadEdge)} at {b.m_CurvePosition:0.00}";
            }
            else
                text += " [not a Building]";
            if (EntityManager.HasComponent<Hospital>(building))
                text += " [hospital]";
            if (EntityManager.HasComponent<DeathcareFacility>(building))
                text += " [deathcare]";
            text += Where(building);
            return text;
        }

        /// <summary>The street a building faces: its asset, and how many car and pedestrian lanes it has.</summary>
        private string RoadInfo(Entity edge)
        {
            int car = 0, walk = 0, parking = 0, other = 0;
            if (EntityManager.HasBuffer<Game.Net.SubLane>(edge))
            {
                DynamicBuffer<Game.Net.SubLane> lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
                for (int i = 0; i < lanes.Length; i++)
                {
                    Entity lane = lanes[i].m_SubLane;
                    if (EntityManager.HasComponent<Game.Net.CarLane>(lane)) car++;
                    else if (EntityManager.HasComponent<Game.Net.PedestrianLane>(lane)) walk++;
                    else if (EntityManager.HasComponent<Game.Net.ParkingLane>(lane)) parking++;
                    else other++;
                }
            }
            return $"\"{Name(edge)}\" #{edge.Index} (car lanes {car}, walk {walk}, parking {parking}, other {other})";
        }

        private string Where(Entity e)
        {
            if (!EntityManager.HasComponent<Game.Objects.Transform>(e))
                return "";
            Unity.Mathematics.float3 p = EntityManager.GetComponentData<Game.Objects.Transform>(e).m_Position;
            return $" pos ({p.x:0}, {p.z:0})";
        }

        private string TargetOf(Entity transport)
        {
            if (!EntityManager.HasComponent<Game.Common.Target>(transport))
                return "";
            Entity t = EntityManager.GetComponentData<Game.Common.Target>(transport).m_Target;
            return t == Entity.Null ? ", going nowhere" : $", going to {Name(t)} #{t.Index}";
        }

        private string HomeOf(Entity cim)
        {
            Entity household = EntityManager.GetComponentData<HouseholdMember>(cim).m_Household;
            if (!EntityManager.HasComponent<PropertyRenter>(household))
                return ", homeless";
            Entity home = EntityManager.GetComponentData<PropertyRenter>(household).m_Property;
            return $", home {Name(home)} #{home.Index}";
        }

        private string Name(Entity e)
        {
            if (e == Entity.Null || !EntityManager.Exists(e) || !EntityManager.HasComponent<PrefabRef>(e))
                return "(none)";
            return m_PrefabSystem.GetPrefabName(EntityManager.GetComponentData<PrefabRef>(e).m_Prefab);
        }
    }
}
